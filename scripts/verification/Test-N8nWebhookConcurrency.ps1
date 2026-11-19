param([switch]$ConfirmDeterministicWorkflow)

$ErrorActionPreference = 'Stop'
if (-not $ConfirmDeterministicWorkflow) {
    throw 'Explicit confirmation of the local no-AI/no-side-effect workflow is required.'
}

# Manual diagnostic only: no external provider, no raw response or credential output.
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$workflow = Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json') | ConvertFrom-Json
$allowedNodes = @('n8n-nodes-base.webhook', 'n8n-nodes-base.code', 'n8n-nodes-base.respondToWebhook')
if ($workflow.id -ne 'AiCCN8nWebhookV1' -or @($workflow.nodes | Where-Object { $_.type -notin $allowedNodes }).Count) {
    throw 'Only the local deterministic workflow export is allowed.'
}

$entry = [IO.File]::ReadAllLines((Join-Path $repoRoot '.env')) | Where-Object { $_ -match '^N8N_AICONTROLCENTER_WEBHOOK_SECRET=' }
if (@($entry).Count -ne 1) { throw 'A unique local n8n signing secret is required.' }
$secret = ($entry -split '=', 2)[1].Trim().Trim('"').Trim("'")
if ($secret.Length -lt 32) { throw 'The local n8n signing secret is too short.' }
function ConvertTo-Base64Url([byte[]]$Bytes) {
    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}
$now = [DateTimeOffset]::UtcNow
$key = 'concurrency-' + [Guid]::NewGuid().ToString('N')
$header = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"HS256","typ":"JWT"}'))
$payload = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes((@{
    iss = 'AiControlCenter.Integrations'; aud = 'AiControlCenter.N8n'; sub = 'concurrency-diagnostic'
    jti = $key; iat = $now.ToUnixTimeSeconds(); nbf = $now.AddSeconds(-5).ToUnixTimeSeconds(); exp = $now.AddMinutes(1).ToUnixTimeSeconds()
} | ConvertTo-Json -Compress)))
$hmac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($secret))
try { $signature = ConvertTo-Base64Url ($hmac.ComputeHash([Text.Encoding]::ASCII.GetBytes("$header.$payload"))) }
finally { $hmac.Dispose() }
$jwt = "$header.$payload.$signature"
$body = @{
    contractVersion = 'aicontrolcenter.n8n-webhook.v1'; correlationId = $key; idempotencyKey = $key
    runtimeConnectionReference = 'concurrency-diagnostic'; input = 'deterministic echo only'; deadlineAt = $now.AddMinutes(1).ToString('O')
} | ConvertTo-Json -Compress
$client = [Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromSeconds(15)
$messages = @(); $responses = @()
try {
    $tasks = @(1..2 | ForEach-Object {
        $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, 'http://127.0.0.1:5678/webhook/aicontrolcenter-agent-v1')
        $message.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $jwt)
        [void]$message.Headers.TryAddWithoutValidation('Idempotency-Key', $key)
        $message.Content = [Net.Http.StringContent]::new($body, [Text.Encoding]::UTF8, 'application/json')
        $messages += $message
        $client.SendAsync($message)
    })
    $responses = [Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[Net.Http.HttpResponseMessage][]]$tasks).GetAwaiter().GetResult()
    $results = @($responses | ForEach-Object {
        $status = [int]$_.StatusCode
        if ($status -ne 200) { throw 'The local deterministic webhook rejected the concurrency diagnostic.' }
        $json = $_.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($json.correlationId -ne $key -or $json.idempotencyKey -ne $key -or $json.executionId -notmatch '^\d+$') {
            throw 'The local webhook response did not match the diagnostic contract.'
        }
        [pscustomobject]@{ HttpStatus = $status; ExecutionId = $json.executionId; State = $json.status }
    })
    [pscustomobject]@{
        CorrelationId = $key; Requests = 2
        DistinctUpstreamExecutions = @($results.ExecutionId | Select-Object -Unique).Count
        Results = $results
        DeduplicationGuaranteed = $false
    } | ConvertTo-Json -Depth 4
}
catch { throw 'Local n8n concurrency diagnostic failed; raw transport response suppressed.' }
finally {
    foreach ($response in $responses) { $response.Dispose() }
    foreach ($message in $messages) { $message.Dispose() }
    $client.Dispose(); $secret = $jwt = $entry = $null
}
