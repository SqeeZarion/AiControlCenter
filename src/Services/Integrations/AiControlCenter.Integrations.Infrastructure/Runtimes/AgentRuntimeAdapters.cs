using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal abstract class HttpAgentRuntimeAdapter(IHttpClientFactory clients, TimeProvider timeProvider)
    : IAgentRuntimeAdapter
{
    private const int MaxResponseBytes = 1_048_576;
    protected const int MaxResultCharacters = 4_000;
    protected IHttpClientFactory Clients { get; } = clients;
    protected TimeProvider TimeProvider { get; } = timeProvider;
    public abstract AgentRuntimeKind RuntimeType { get; }
    public abstract Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken);
    public abstract Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret,
        CancellationToken cancellationToken);
    public abstract Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken cancellationToken);
    public abstract Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, CancellationToken cancellationToken);
    public abstract Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken);

    protected HttpClient Client(AgentRuntimeConnection connection, string? secret)
    {
        var client = Clients.CreateClient("agent-runtime");
        client.BaseAddress = new Uri(connection.Endpoint.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(15);
        if (!string.IsNullOrWhiteSpace(secret))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return client;
    }

    protected static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes) return null;
        await using var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        if (!TryCreateDecodedStream(response, rawStream, out var stream)) return null;
        await using var decodedStream = stream;
        using var bounded = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            int read;
            try { read = await decodedStream.ReadAsync(buffer, cancellationToken); }
            catch (InvalidDataException) { return null; }
            if (read == 0) break;
            total += read;
            if (total > MaxResponseBytes) return null;
            bounded.Write(buffer, 0, read);
        }
        bounded.Position = 0;
        try { return await JsonDocument.ParseAsync(bounded, cancellationToken: cancellationToken); }
        catch (JsonException) { return null; }
    }

    protected static async Task<HttpResponseMessage> GetAsync(HttpClient client, string requestUri,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        return await SendAsync(client, request, cancellationToken);
    }

    protected static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken cancellationToken) => client.SendAsync(request,
        HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    private static bool TryCreateDecodedStream(HttpResponseMessage response, Stream rawStream,
        out Stream decodedStream)
    {
        var encodings = response.Content.Headers.ContentEncoding;
        if (encodings.Count == 0)
        {
            decodedStream = rawStream;
            return true;
        }
        if (encodings.Count != 1)
        {
            decodedStream = Stream.Null;
            return false;
        }
        decodedStream = encodings.Single().ToLowerInvariant() switch
        {
            "gzip" => new GZipStream(rawStream, CompressionMode.Decompress, leaveOpen: true),
            "deflate" => new DeflateStream(rawStream, CompressionMode.Decompress, leaveOpen: true),
            "br" => new BrotliStream(rawStream, CompressionMode.Decompress, leaveOpen: true),
            _ => Stream.Null,
        };
        return !ReferenceEquals(decodedStream, Stream.Null);
    }

    protected static AgentRuntimeStatusResult Failure(HttpStatusCode status, string operation) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            new(AgentRuntimeExecutionState.Failed, null, "runtime_authentication_failed",
                $"{operation} was rejected by the runtime.", null),
        HttpStatusCode.TooManyRequests => new(AgentRuntimeExecutionState.Failed, null,
            "runtime_rate_limited", $"{operation} was rate limited.", null),
        _ when (int)status >= 500 => new(AgentRuntimeExecutionState.Failed, null,
            "runtime_temporarily_unavailable", $"{operation} is temporarily unavailable.", null),
        _ => new(AgentRuntimeExecutionState.Failed, null, "runtime_request_rejected",
            $"{operation} was rejected.", null),
    };
}

internal sealed class HermesAgentRuntimeAdapter(IHttpClientFactory clients, TimeProvider timeProvider)
    : HttpAgentRuntimeAdapter(clients, timeProvider)
{
    public override AgentRuntimeKind RuntimeType => AgentRuntimeKind.Hermes;

    public override async Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken)
    {
        try
        {
            using var client = Client(connection, secret);
            using var response = await GetAsync(client, "v1/capabilities", cancellationToken);
            if (!response.IsSuccessStatusCode) return Unavailable("Hermes capabilities endpoint is unavailable.");
            using var json = await ReadJsonAsync(response, cancellationToken);
            var features = json?.RootElement.TryGetProperty("features", out var value) == true ? value : default;
            var start = Bool(features, "run_submission");
            var status = Bool(features, "run_status");
            var cancel = Bool(features, "run_stop");
            return new(true, false, start, status, cancel, false, true,
                "Hermes Runs API v1", start && status
                    ? "Experimental: health/capabilities only; provider-backed execution has not been live verified."
                    : "Hermes does not advertise the required Runs API.",
                SupportsPolling: status, SupportsAsyncResult: status,
                VerificationSource: "https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server",
                Experimental: true);
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        { return Unavailable("Hermes capabilities endpoint is unreachable."); }
    }

    public override async Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = Client(connection, secret);
            using var response = await GetAsync(client, "v1/health", cancellationToken);
            return new(response.IsSuccessStatusCode, response.IsSuccessStatusCode ? "healthy" : "health_rejected",
                response.IsSuccessStatusCode ? null : "Hermes health check failed.", TimeProvider.GetUtcNow());
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        { return new(false, "health_unreachable", "Hermes is unreachable.", TimeProvider.GetUtcNow()); }
    }

    public override async Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken cancellationToken)
    {
        using var client = Client(connection, secret);
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/runs")
        {
            Content = JsonContent.Create(new { input = request.Input, instructions = request.SystemPrompt }),
        };
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        message.Headers.TryAddWithoutValidation("X-Hermes-Session-Key", $"aicontrolcenter:{request.OwnerUserId:N}:{request.RunId:N}");
        try
        {
            using var response = await SendAsync(client, message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var failure = Failure(response.StatusCode, "Hermes run submission");
                var outcomeUnknown = (int)response.StatusCode >= 500;
                return new(outcomeUnknown ? AgentRuntimeExecutionState.Ambiguous : failure.State,
                    outcomeUnknown ? AgentRuntimeDispatchEvidence.OutcomeUnknown : AgentRuntimeDispatchEvidence.NotStarted,
                    null, null,
                    failure.SafeErrorCode, failure.SafeError, null);
            }
            using var json = await ReadJsonAsync(response, cancellationToken);
            var id = String(json, "run_id");
            if (string.IsNullOrWhiteSpace(id))
                return new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
                    null, null, "hermes_run_id_missing", "Hermes accepted the request without a run identifier.", null);
            return new(AgentRuntimeExecutionState.Submitted, AgentRuntimeDispatchEvidence.TransportAccepted,
                id, null, null, null, TimeProvider.GetUtcNow().AddSeconds(2));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
                null, null, "hermes_submit_timeout", "Hermes submission outcome is unknown.", null);
        }
        catch (HttpRequestException)
        {
            return new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
                null, null, "hermes_transport_failure", "Hermes submission outcome is unknown.", null);
        }
    }

    public override async Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, CancellationToken cancellationToken)
    {
        using var client = Client(connection, secret);
        try
        {
            using var response = await GetAsync(client,
                $"v1/runs/{Uri.EscapeDataString(externalExecutionId)}", cancellationToken);
            if (!response.IsSuccessStatusCode) return Failure(response.StatusCode, "Hermes run status");
            using var json = await ReadJsonAsync(response, cancellationToken);
            var status = String(json, "status")?.ToLowerInvariant();
            var output = String(json, "output");
            if (status is "completed" or "succeeded" && output?.Length > MaxResultCharacters)
                return new(AgentRuntimeExecutionState.Failed, null, "runtime_result_too_large",
                    "Hermes returned a result that exceeds the persistence limit.", null);
            return status switch
            {
                "completed" or "succeeded" => new(AgentRuntimeExecutionState.Succeeded,
                    output, null, null, null),
                "failed" => new(AgentRuntimeExecutionState.Failed, null, "hermes_run_failed", "Hermes run failed.", null),
                "cancelled" => new(AgentRuntimeExecutionState.Cancelled, null, "hermes_run_cancelled", "Hermes run was cancelled.", null),
                "interrupted" => new(AgentRuntimeExecutionState.Failed, null, "hermes_run_interrupted",
                    "Hermes run was interrupted.", null),
                "unknown" => new(AgentRuntimeExecutionState.Ambiguous, null, "hermes_run_outcome_unknown",
                    "Hermes reported an unknown execution outcome.", null),
                "queued" or "started" or "running" or "stopping" or "waiting_for_approval" =>
                    new(AgentRuntimeExecutionState.Running, null, null, null,
                        TimeProvider.GetUtcNow().AddSeconds(2)),
                _ => new(AgentRuntimeExecutionState.Ambiguous, null, "hermes_run_status_unknown",
                    "Hermes returned an unrecognized run status.", null),
            };
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(AgentRuntimeExecutionState.Running, null,
            "hermes_status_unavailable", "Hermes status is temporarily unavailable.", TimeProvider.GetUtcNow().AddSeconds(5));
        }
    }

    public override async Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken)
    {
        using var client = Client(connection, secret);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"v1/runs/{Uri.EscapeDataString(externalExecutionId)}/stop");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        try
        {
            using var response = await SendAsync(client, request, cancellationToken);
            return response.IsSuccessStatusCode
                ? new(AgentRuntimeExecutionState.Running, null, null, null,
                    TimeProvider.GetUtcNow().AddSeconds(2))
                : Failure(response.StatusCode, "Hermes run cancellation");
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(AgentRuntimeExecutionState.Ambiguous, null,
            "hermes_cancel_outcome_unknown", "Hermes cancellation outcome is unknown.", null);
        }
    }

    private static bool Bool(JsonElement features, string name) => features.ValueKind == JsonValueKind.Object
        && features.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    private static string? String(JsonDocument? json, string name) => json is not null
        && json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    private static AgentRuntimeCapabilities Unavailable(string reason) =>
        new(true, false, false, false, false, false, true, "Hermes Runs API v1", reason);
}

internal sealed partial class N8nAgentRuntimeAdapter(IHttpClientFactory clients, TimeProvider timeProvider,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    : HttpAgentRuntimeAdapter(clients, timeProvider)
{
    private const string ContractVersion = "aicontrolcenter.n8n-webhook.v1";
    private const int MinimumSigningSecretLength = 32;

    public override AgentRuntimeKind RuntimeType => AgentRuntimeKind.N8n;
    public override Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(connection.ConfigurationJson);
        if (N8nAsyncContract.IsAsync(connection)) return Task.FromResult(AsyncCapabilities(connection, secret));
        var contract = document.RootElement.TryGetProperty("contract", out var value) ? value.GetString() : null;
        var webhookPath = document.RootElement.TryGetProperty("webhookPath", out var pathValue)
            ? pathValue.GetString() : null;
        var configured = string.Equals(contract, ContractVersion, StringComparison.Ordinal)
            && IsSafeRelativePath(webhookPath);
        var ready = configured && secret?.Length >= MinimumSigningSecretLength;
        return Task.FromResult(new AgentRuntimeCapabilities(true, false, ready, false, false,
            false, false, "AiControlCenter n8n synchronous webhook contract v1", ready
                ? "Experimental: upstream durable pre-execution deduplication is not guaranteed; execution is blocked."
                : configured
                    ? "Configure a write-only n8n JWT signing secret with at least 32 characters."
                    : "n8n workflows have no universal result contract; configure the verified AiControlCenter workflow contract.",
            SupportsPolling: false, SupportsAsyncResult: false,
            VerificationSource: "Pinned n8n 2.47.5: deterministic webhook verified; concurrent identical keys create separate executions",
            Experimental: true));
    }
    public override async Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret,
        CancellationToken cancellationToken)
    {
        try
        {
            // n8n's readiness endpoint is intentionally anonymous. Do not send the
            // write-only webhook signing secret to an endpoint that does not need it.
            using var client = Client(connection, null); using var response = await GetAsync(client, "healthz", cancellationToken);
            return new(response.IsSuccessStatusCode, response.IsSuccessStatusCode ? "healthy" : "health_rejected",
                response.IsSuccessStatusCode ? null : "n8n health check failed.", TimeProvider.GetUtcNow());
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        { return new(false, "health_unreachable", "n8n is unreachable.", TimeProvider.GetUtcNow()); }
    }
    public override async Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken cancellationToken)
    {
        if (N8nAsyncContract.IsAsync(connection)) return await StartAsyncV2(connection, secret, request, cancellationToken);
        using var document = JsonDocument.Parse(connection.ConfigurationJson);
        var path = document.RootElement.TryGetProperty("webhookPath", out var value) ? value.GetString() : null;
        if (!IsSafeRelativePath(path)) return new(AgentRuntimeExecutionState.Failed,
            AgentRuntimeDispatchEvidence.NotStarted, null, null, "n8n_webhook_not_configured",
            "n8n webhook path must be a safe relative path.", null);
        if (string.IsNullOrEmpty(secret) || secret.Length < MinimumSigningSecretLength)
            return new(AgentRuntimeExecutionState.Failed,
            AgentRuntimeDispatchEvidence.NotStarted, null, null, "n8n_authentication_not_configured",
            "n8n JWT authentication is not configured.", null);
        var relativePath = path!.Trim().TrimStart('/');
        var connectionReference = ConnectionReference(connection);
        using var client = Client(connection, null);
        using var message = new HttpRequestMessage(HttpMethod.Post, relativePath)
        {
            Content = JsonContent.Create(new
            {
                contractVersion = ContractVersion,
                correlationId = request.CorrelationId,
                idempotencyKey = request.IdempotencyKey,
                runtimeConnectionReference = connectionReference,
                input = request.Input,
                deadlineAt = request.DeadlineAt
            })
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            CreateJwt(secret, connection, request));
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        try
        {
            using var response = await SendAsync(client, message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                using var rejected = await ReadJsonAsync(response, cancellationToken);
                var rejectedExecutionId = String(rejected, "executionId");
                var rejectedCode = String(rejected, "errorCode");
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                    && string.Equals(rejectedCode, "contract_version_unsupported", StringComparison.Ordinal))
                    return new(AgentRuntimeExecutionState.Failed,
                        string.IsNullOrWhiteSpace(rejectedExecutionId)
                            ? AgentRuntimeDispatchEvidence.NotStarted
                            : AgentRuntimeDispatchEvidence.TransportAccepted,
                        rejectedExecutionId, null, "n8n_contract_version_rejected",
                        "n8n rejected the runtime contract version.", null);
                var failure = Failure(response.StatusCode, "n8n webhook");
                var outcomeUnknown = (int)response.StatusCode >= 500;
                return new(outcomeUnknown ? AgentRuntimeExecutionState.Ambiguous : failure.State,
                    outcomeUnknown ? AgentRuntimeDispatchEvidence.OutcomeUnknown : AgentRuntimeDispatchEvidence.NotStarted,
                    null, null,
                    failure.SafeErrorCode, failure.SafeError, null);
            }
            using var json = await ReadJsonAsync(response, cancellationToken);
            var externalId = String(json, "executionId");
            var output = String(json, "output");
            if (string.IsNullOrWhiteSpace(externalId)) return new(AgentRuntimeExecutionState.Ambiguous,
                AgentRuntimeDispatchEvidence.OutcomeUnknown, null, null, "n8n_execution_id_missing",
                "n8n accepted the webhook without an execution identifier.", null);
            if (output is null)
                return new(AgentRuntimeExecutionState.Ambiguous,
                    AgentRuntimeDispatchEvidence.TransportAccepted, externalId, null,
                    "n8n_result_missing", "n8n accepted the webhook but did not return a terminal result.", null);
            if (!string.Equals(String(json, "contractVersion"), ContractVersion, StringComparison.Ordinal)
                || !string.Equals(String(json, "correlationId"), request.CorrelationId, StringComparison.Ordinal)
                || !string.Equals(String(json, "idempotencyKey"), request.IdempotencyKey, StringComparison.Ordinal)
                || !string.Equals(String(json, "runtimeConnectionReference"), connectionReference,
                    StringComparison.Ordinal)
                || !string.Equals(String(json, "status"), "succeeded", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(String(json, "workflowVersion")))
                return new(AgentRuntimeExecutionState.Ambiguous,
                    AgentRuntimeDispatchEvidence.TransportAccepted, externalId, null,
                    "n8n_response_contract_invalid",
                    "n8n returned a response that does not match the verified runtime contract.", null);
            if (output.Length > MaxResultCharacters)
                return new(AgentRuntimeExecutionState.Failed,
                    AgentRuntimeDispatchEvidence.TransportAccepted, externalId, null,
                    "runtime_result_too_large", "n8n returned a result that exceeds the persistence limit.", null);
            return new(AgentRuntimeExecutionState.Succeeded,
                AgentRuntimeDispatchEvidence.TransportAccepted, externalId, output, null, null, null);
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(AgentRuntimeExecutionState.Ambiguous,
            AgentRuntimeDispatchEvidence.OutcomeUnknown, null, null, "n8n_dispatch_outcome_unknown",
            "n8n dispatch outcome is unknown.", null);
        }
    }
    public override Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, CancellationToken cancellationToken) => Task.FromResult(new AgentRuntimeStatusResult(
            AgentRuntimeExecutionState.Failed, null, "n8n_status_not_supported",
            "The configured n8n contract does not support polling.", null));
    public override Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) => Task.FromResult(
            new AgentRuntimeStatusResult(AgentRuntimeExecutionState.Failed, null, "n8n_cancel_not_supported",
                "The configured n8n contract does not support cancellation.", null));

    private static bool IsSafeRelativePath(string? path)
    {
        var value = path?.Trim();
        return !string.IsNullOrWhiteSpace(value)
            && !value.StartsWith("//", StringComparison.Ordinal)
            && !value.Contains('\\')
            && !value.Contains('#')
            && !Uri.TryCreate(value, UriKind.Absolute, out _)
            && Uri.TryCreate(value.TrimStart('/'), UriKind.Relative, out _);
    }

    private static string ConnectionReference(AgentRuntimeConnection connection)
    {
        var bytes = Encoding.UTF8.GetBytes($"{connection.OwnerUserId:N}:{connection.Id:N}");
        return Convert.ToHexStringLower(SHA256.HashData(bytes))[..32];
    }

    private string CreateJwt(string secret, AgentRuntimeConnection connection, AgentRuntimeStartRequest request)
    {
        var now = TimeProvider.GetUtcNow();
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = "AiControlCenter.Integrations",
            aud = "AiControlCenter.N8n",
            sub = ConnectionReference(connection),
            jti = request.OperationId,
            iat = now.ToUnixTimeSeconds(),
            nbf = now.AddSeconds(-5).ToUnixTimeSeconds(),
            exp = now.AddMinutes(1).ToUnixTimeSeconds(),
        }));
        var unsigned = $"{header}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Base64UrlEncode(hmac.ComputeHash(Encoding.ASCII.GetBytes(unsigned)));
        return $"{unsigned}.{signature}";
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> value) => Convert.ToBase64String(value)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? String(JsonDocument? json, string name) => json is not null
        && json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

internal sealed class OpenClawAgentRuntimeAdapter : IAgentRuntimeAdapter
{
    public AgentRuntimeKind RuntimeType => AgentRuntimeKind.OpenClaw;
    private static AgentRuntimeCapabilities Capabilities => new(true, false, false, false, false, false, false,
        "OpenClaw Gateway WebSocket protocol", "OpenClaw requires a versioned WebSocket transport that is not enabled in this build.",
        VerificationSource: "https://docs.openclaw.ai/gateway/protocol");
    public Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection, string? secret,
        CancellationToken cancellationToken) => Task.FromResult(Capabilities);
    public Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentRuntimeHealth(false, "openclaw_transport_not_configured", Capabilities.SafeReason, DateTimeOffset.UtcNow));
    public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret, AgentRuntimeStartRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentRuntimeStartResult(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted,
            null, null, "openclaw_transport_not_configured", Capabilities.SafeReason, null));
    public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret, string externalExecutionId, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentRuntimeStatusResult(AgentRuntimeExecutionState.Failed, null, "openclaw_transport_not_configured", Capabilities.SafeReason, null));
    public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret, string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) =>
        GetStatusAsync(connection, secret, externalExecutionId, cancellationToken);
}
