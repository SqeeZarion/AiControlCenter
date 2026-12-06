using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

// Durable transport shared by internal recovery and the explicitly gated production adapter.
internal sealed class OpenClawInternalRuntime(IOpenClawRuntimeCredentials credentials, IOpenClawExecutionStore store,
    IOpenClawSessionFactory sessions, AgentRuntimeEndpointPolicy policy, TimeProvider? timeProvider = null,
    IOpenClawControlledAdmission? admission = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public Task<AgentRuntimeStartResult> StartAsync(Guid connectionId, AgentRuntimeStartRequest request, CancellationToken ct) =>
        StartAsync(connectionId, request, OpenClawSystemInstructions.None, ct);

    public async Task<AgentRuntimeStartResult> StartAsync(Guid connectionId, AgentRuntimeStartRequest request,
        OpenClawSystemInstructions instructions, CancellationToken ct) => await StartCoreAsync(connectionId, request, instructions, false, ct);

    public Task<AgentRuntimeStartResult> StartControlledAsync(Guid connectionId, AgentRuntimeStartRequest request,
        OpenClawSystemInstructions instructions, CancellationToken ct) => StartCoreAsync(connectionId, request, instructions, true, ct);

    private async Task<AgentRuntimeStartResult> StartCoreAsync(Guid connectionId, AgentRuntimeStartRequest request,
        OpenClawSystemInstructions instructions, bool controlled, CancellationToken ct)
    {
        var claimed = false;
        var bindingLookupUncertain = false;
        try
        {
            instructions.Validate(request);
            if (connectionId == Guid.Empty || request.OwnerUserId == Guid.Empty || request.ExecutionId is null || request.ExecutionId == Guid.Empty
                || request.IdempotencyKey.Length is < 1 or > 160 || string.IsNullOrWhiteSpace(request.Input)
                || request.Input.Length > 16000
                || request.CallbackUrl is not null || request.CallbackToken is not null)
                throw new OpenClawTransportException("openclaw_request_unsupported");
            var requestHash = instructions.BindHash(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.OwnerUserId,
                request.RunId,
                request.ExecutionId,
                request.StepSequence,
                request.OperationId,
                request.IdempotencyKey,
                request.Input,
                request.SystemPrompt,
                request.DeadlineAt
            }))));
            // The original dispatch deadline must not cancel lookup or erase persisted execution history.
            bindingLookupUncertain = true;
            var existing = await store.FindAsync(request.OwnerUserId, connectionId, request.ExecutionId.Value, request.IdempotencyKey, ct);
            if (existing is not null) return Replay(existing, connectionId, request, requestHash);
            bindingLookupUncertain = false;
            using var executionDeadline = new CancellationTokenSource(RequireActiveDeadline(request), clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, executionDeadline.Token);
            ct = linked.Token;
            var loaded = await credentials.LoadAsync(request.OwnerUserId, connectionId, null, null, ct);
            using (var profile = JsonDocument.Parse(loaded.Connection.ConfigurationJson))
            {
                if (!controlled && profile.RootElement.TryGetProperty("contractVersion", out _))
                    throw new OpenClawTransportException("openclaw_profile_dispatch_not_enabled");
                if (controlled && OpenClawProfileConfiguration.Parse(loaded.Connection.ConfigurationJson).AgentId != instructions.ProfileAgentId)
                    throw new OpenClawTransportException("openclaw_approval_stale");
            }
            var endpoint = OpenClawEndpoint.Validate(loaded.Connection, policy);
            RequireActiveDeadline(request);
            await using var session = controlled ? null : await sessions.ConnectAsync(loaded.Connection, loaded.Material, ct);
            RequireActiveDeadline(request);
            var binding = new OpenClawExecutionBinding
            {
                OwnerUserId = request.OwnerUserId,
                RuntimeConnectionId = connectionId,
                ExecutionId = request.ExecutionId.Value,
                IdempotencyKey = request.IdempotencyKey,
                RequestHash = requestHash,
                EndpointHash = endpoint.Hash,
                CredentialVersion = loaded.Version,
                ClaimToken = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow
            };
            // A lost claim response may hide a concurrent winner; it is not proof of absence either.
            bindingLookupUncertain = true;
            bool won;
            try
            {
                won = controlled
                    ? await (admission ?? throw new OpenClawTransportException("openclaw_execution_disabled")).ClaimAsync(binding, ct)
                    : await store.ClaimAsync(binding, ct);
            }
            catch (OpenClawTransportException e) when (e.Code is "openclaw_credentials_unavailable" or "openclaw_connection_not_found"
                or "openclaw_execution_disabled" || e.Code.StartsWith("openclaw_approval", StringComparison.Ordinal))
            {
                // These explicit admission rejections occur before the store's INSERT, not on a storage failure.
                bindingLookupUncertain = false;
                throw;
            }
            if (!won)
            {
                existing = await store.FindAsync(request.OwnerUserId, connectionId, binding.ExecutionId, binding.IdempotencyKey, ct)
                    ?? throw new OpenClawTransportException("openclaw_store_unavailable");
                return Replay(existing, connectionId, request, requestHash);
            }
            claimed = true;
            RequireActiveDeadline(request);
            ct.ThrowIfCancellationRequested();
            await using var controlledSession = controlled ? await sessions.ConnectAsync(loaded.Connection, loaded.Material, ct) : null;
            RequireActiveDeadline(request);
            ct.ThrowIfCancellationRequested();
            var accepted = await (controlledSession ?? session!).StartAsync(request, ct, instructions);
            // Persist independently of caller cancellation: return acceptance only after this commit.
            await store.AcceptAsync(binding, accepted.RunId, CancellationToken.None);
            return new(AgentRuntimeExecutionState.Submitted, AgentRuntimeDispatchEvidence.TransportAccepted, accepted.RunId,
                null, null, null, DateTimeOffset.UtcNow.AddSeconds(1));
        }
        catch (Exception e)
        {
            if (claimed) return Unknown();
            if (bindingLookupUncertain) return Unknown(e is OpenClawTransportException typedLookup ? typedLookup.Code
                : e is OperationCanceledException ? "openclaw_binding_lookup_cancelled" : "openclaw_binding_lookup_unavailable");
            return new(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted,
                null, null, e is OpenClawTransportException typed ? typed.Code
                    : e is OperationCanceledException ? "openclaw_cancelled_before_dispatch" : "openclaw_preflight_failed",
                "OpenClaw could not start safely.", null);
        }
    }
    public async Task<AgentRuntimeStatusResult> ObserveAsync(Guid owner, Guid connectionId, Guid executionId, CancellationToken ct)
    {
        try
        {
            var binding = await store.FindAsync(owner, connectionId, executionId, "", ct)
                ?? throw new OpenClawTransportException("openclaw_binding_not_found");
            if (binding.Status == "Terminal") return JsonSerializer.Deserialize<AgentRuntimeStatusResult>(binding.ResultJson!)!;
            if (binding.UpstreamRunId is null) return Status(Unknown());
            var loaded = await credentials.LoadAsync(owner, connectionId, binding.CredentialVersion, binding.EndpointHash, ct);
            await using var session = await sessions.ConnectAsync(loaded.Connection, loaded.Material, ct);
            var observation = await session.WaitAsync(binding.UpstreamRunId, binding.ReceiptTurnId, ct);
            if (observation.Result.State is AgentRuntimeExecutionState.Submitted or AgentRuntimeExecutionState.Running) return observation.Result;
            var saved = await store.CompleteAsync(binding, observation, ct);
            return JsonSerializer.Deserialize<AgentRuntimeStatusResult>(saved.ResultJson!)!;
        }
        catch (OpenClawTransportException e)
        { return new(AgentRuntimeExecutionState.Submitted, null, e.Code, "OpenClaw observation unavailable; no new run was sent.", DateTimeOffset.UtcNow.AddSeconds(1)); }
    }
    private TimeSpan RequireActiveDeadline(AgentRuntimeStartRequest request)
    {
        var remaining = request.DeadlineAt - clock.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : throw new OpenClawTransportException("openclaw_deadline_expired");
    }
    private static AgentRuntimeStartResult Replay(OpenClawExecutionBinding binding, Guid connectionId, AgentRuntimeStartRequest request, string hash)
    {
        if (binding.OwnerUserId != request.OwnerUserId || binding.RuntimeConnectionId != connectionId
            || binding.ExecutionId != request.ExecutionId || binding.IdempotencyKey != request.IdempotencyKey || binding.RequestHash != hash)
            return new(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted, null, null,
                "openclaw_execution_content_conflict", "Execution binding conflicts with this request.", null);
        if (binding.Status == "Terminal")
        {
            var result = JsonSerializer.Deserialize<AgentRuntimeStatusResult>(binding.ResultJson!)!;
            return new(result.State, AgentRuntimeDispatchEvidence.TransportAccepted, binding.UpstreamRunId,
                result.Output, result.SafeErrorCode, result.SafeError, result.NextPollAt);
        }
        return binding.UpstreamRunId is null ? Unknown() : new(AgentRuntimeExecutionState.Submitted,
            AgentRuntimeDispatchEvidence.TransportAccepted, binding.UpstreamRunId, null, null, null, DateTimeOffset.UtcNow.AddSeconds(1));
    }
    private static AgentRuntimeStartResult Unknown(string code = "openclaw_outcome_unknown") => new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
        null, null, code, "Run acceptance is unknown. Do not dispatch again.", null);
    private static AgentRuntimeStatusResult Status(AgentRuntimeStartResult result) => new(result.State, result.Output,
        result.SafeErrorCode, result.SafeError, result.NextPollAt);
}
