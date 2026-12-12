using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiControlCenter.Orchestrator.Application;

namespace AiControlCenter.Orchestrator.Api;

public static class N8nCallbackEndpoints
{
    public const string Contract = "aicontrolcenter.n8n-async.v2";
    public const string Path = "/v1/agent-runtime-callbacks/n8n/v2";
    public const int MaximumBytes = 32768;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };

    public static void MapN8nCallbacks(this WebApplication app) => app.MapPost(Path, ReceiveAsync).AllowAnonymous();

    private static async Task<IResult> ReceiveAsync(HttpContext context, IConfiguration configuration,
        N8nCallbackApplicationService callbacks, N8nCallbackKeyRing keys, TimeProvider clock)
    {
        if (!configuration.GetValue<bool>("AgentRuntimes:N8nAsync:Enabled")) return Results.NotFound();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            if (context.Request.Headers.ContentEncoding.Count > 0) return Error(400, "callback_encoding_rejected");
            if (context.Request.ContentLength > MaximumBytes) return Error(413, "callback_body_too_large");
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, token)) > 0)
            {
                if (body.Length + read > MaximumBytes) return Error(413, "callback_body_too_large");
                body.Write(buffer, 0, read);
            }
            var timestamp = context.Request.Headers["X-AiCC-Timestamp"].ToString();
            if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                || seconds < clock.GetUtcNow().ToUnixTimeSeconds() - 300
                || seconds > clock.GetUtcNow().ToUnixTimeSeconds() + 30)
                return Error(401, "callback_timestamp_rejected");
            var signature = context.Request.Headers["X-AiCC-Signature"].ToString();
            if (signature.Length != 64 || !signature.All(Uri.IsHexDigit)) return Error(401, "callback_signature_rejected");
            var bytes = body.ToArray();
            // Unauthenticated parsing extracts ONLY a lookup hint. It never authorizes or
            // chooses keys from payload IDs. Stored owner/connection/reference/version do that.
            using var lookup = JsonDocument.Parse(bytes);
            if (lookup.RootElement.ValueKind != JsonValueKind.Object
                || !lookup.RootElement.TryGetProperty("callbackCorrelationId", out var correlationValue)
                || correlationValue.ValueKind != JsonValueKind.String
                || !correlationValue.TryGetGuid(out var correlation) || correlation == Guid.Empty)
                return Error(400, "callback_contract_rejected");
            var binding = await callbacks.FindBindingAsync(correlation, token);
            if (!await keys.VerifyAsync(binding, timestamp, bytes, Convert.FromHexString(signature), token))
                return Error(401, "callback_signature_rejected");
            // Only parse after authenticating the original bytes. Owner/Run IDs are not accepted.
            var message = JsonSerializer.Deserialize<N8nCallbackEvent>(bytes, Json);
            if (message is null || message.ContractVersion != binding.Contract || message.CallbackCorrelationId != correlation
                || message.ExecutionId == Guid.Empty || message.ConnectionId == Guid.Empty
                || string.IsNullOrWhiteSpace(message.EventId) || message.EventId.Length > 128
                || string.IsNullOrWhiteSpace(message.UpstreamExecutionId) || message.UpstreamExecutionId.Length > 256
                || message.Status is not ("succeeded" or "failed") || message.Output?.Length > 4000
                || message.Status == "succeeded" && message.Output is null)
                return Error(400, "callback_contract_rejected");
            if (message.ExecutionId != binding.ExecutionId || message.ConnectionId != binding.ConnectionId)
                return Results.NotFound();
            var applied = await callbacks.ApplyAsync(message,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), token);
            return Results.Json(new { accepted = true, applied }, statusCode: applied ? 202 : 200);
        }
        catch (JsonException) { return Error(400, "callback_contract_rejected"); }
        catch (N8nCallbackConflictException) { return Error(409, "callback_event_conflict"); }
        catch (N8nCallbackKeyUnavailableException) { return Error(503, "callback_key_unavailable"); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        { return Error(503, "callback_deadline_exceeded"); }
        catch (IOException) { return Error(503, "callback_not_configured"); }
    }

    private static IResult Error(int status, string code) => Results.Json(new { code }, statusCode: status);
}

internal sealed class N8nCallbackDeadlineWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<N8nCallbackDeadlineWorker> logger) : BackgroundService
{
    private static readonly Action<ILogger, Exception?> ReconciliationUnavailable = LoggerMessage.Define(
        LogLevel.Warning, new EventId(5102, "N8nCallbackDeadlineUnavailable"),
        "n8n callback deadline reconciliation unavailable; no redispatch attempted.");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue<bool>("AgentRuntimes:N8nAsync:Enabled")) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<N8nCallbackApplicationService>().ExpirePendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { ReconciliationUnavailable(logger, null); }
        }
    }
}
