using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using Microsoft.Extensions.Configuration;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal sealed partial class N8nAgentRuntimeAdapter
{
    private AgentRuntimeCapabilities AsyncCapabilities(AgentRuntimeConnection connection, string? secret)
    {
        using var json = JsonDocument.Parse(connection.ConfigurationJson);
        var ready = configuration?.GetValue<bool>("AgentRuntimes:N8nAsync:Enabled") == true
            && secret?.Length >= MinimumSigningSecretLength
            && json.RootElement.TryGetProperty("webhookPath", out var path) && path.GetString() == N8nAsyncContract.WebhookPath
            && CallbackUri() is not null;
        return new(true, false, ready, false, false, ready, false, N8nAsyncContract.Version,
            ready ? "Experimental: requires independent per-connection published async workflow approval."
                : "n8n asynchronous callbacks are disabled or not configured.",
            SupportsAsyncResult: ready, Experimental: true);
    }

    private Uri? CallbackUri() => Uri.TryCreate(configuration?["AgentRuntimes:N8nAsync:CallbackUrl"], UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
        && uri.AbsolutePath.EndsWith("/v1/agent-runtime-callbacks/n8n/v2", StringComparison.Ordinal) ? uri : null;

    private async Task<AgentRuntimeStartResult> StartAsyncV2(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken token)
    {
        if (!AsyncCapabilities(connection, secret).SupportsStart || CallbackUri() is not { } callback
            || request.CallbackCorrelationId is not { } correlation || correlation == Guid.Empty
            || string.IsNullOrWhiteSpace(request.CallbackKeyReference) || request.CallbackKeyReference.Length > 128 || request.CallbackKeyVersion is not > 0
            || request.ExecutionId is null || request.ExecutionId == Guid.Empty || request.CallbackUrl is not null || request.CallbackToken is not null)
            return new(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted,
                null, null, "n8n_async_binding_or_configuration_invalid", "Asynchronous callback binding is unavailable.", null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = Client(connection, null);
        using var message = new HttpRequestMessage(HttpMethod.Post, N8nAsyncContract.WebhookPath)
        {
            Content = JsonContent.Create(new
            {
                contractVersion = N8nAsyncContract.Version,
                callbackCorrelationId = correlation,
                executionId = request.ExecutionId.Value,
                connectionId = connection.Id,
                callbackUrl = callback.AbsoluteUri,
                callbackKeyReference = request.CallbackKeyReference,
                callbackKeyVersion = request.CallbackKeyVersion.Value,
                idempotencyKey = request.IdempotencyKey,
                input = request.Input,
                deadlineAt = request.DeadlineAt,
            }),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateJwt(secret!, connection, request));
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        try
        {
            using var response = await SendAsync(client, message, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                var failure = Failure(response.StatusCode, "n8n async submission");
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new(failure.State, AgentRuntimeDispatchEvidence.NotStarted, null, null, failure.SafeErrorCode, failure.SafeError, null);
                return AsyncUnknown();
            }
            using var json = await ReadJsonAsync(response, deadline.Token);
            var id = String(json, "upstreamExecutionId");
            if (response.StatusCode != HttpStatusCode.Accepted || string.IsNullOrWhiteSpace(id) || id.Length > 256
                || String(json, "contractVersion") != N8nAsyncContract.Version || String(json, "status") != "accepted"
                || !Guid.TryParse(String(json, "callbackCorrelationId"), out var returned) || returned != correlation
                || !Guid.TryParse(String(json, "executionId"), out var execution) || execution != request.ExecutionId
                || !Guid.TryParse(String(json, "connectionId"), out var supplied) || supplied != connection.Id
                || String(json, "callbackKeyReference") != request.CallbackKeyReference
                || json is null || !json.RootElement.TryGetProperty("callbackKeyVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var keyVersion) || keyVersion != request.CallbackKeyVersion)
                return AsyncUnknown();
            return new(AgentRuntimeExecutionState.Submitted, AgentRuntimeDispatchEvidence.TransportAccepted,
                id, null, null, null, null, AwaitingCallback: true);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        { return AsyncUnknown(); }
    }

    private static AgentRuntimeStartResult AsyncUnknown() => new(AgentRuntimeExecutionState.Ambiguous,
        AgentRuntimeDispatchEvidence.OutcomeUnknown, null, null, "n8n_async_acceptance_unknown",
        "Submission outcome is unknown; no retry, fallback or Resume is allowed.", null);
}
