using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal sealed class OpenClawExecutionRecovery(IServiceScopeFactory scopes, OpenClawInternalRuntime runtime)
    : OpenClawDatabase(scopes), IOpenClawExecutionRecovery
{
    public async Task<AgentRuntimeStartResult> ReadAsync(OpenClawRecoveryIdentity identity, CancellationToken cancellationToken)
    {
        if (identity.OwnerUserId == Guid.Empty || identity.ConnectionId == Guid.Empty || identity.ExecutionId == Guid.Empty
            || identity.RuntimeType != AgentRuntimeKind.OpenClaw) return Unknown("openclaw_binding_not_found");
        try
        {
            return await Database(async (db, token) =>
            {
                // Read-only history can survive connection revocation. No endpoint/credential access is needed.
                var owned = await db.AgentRuntimeConnections.AsNoTracking().AnyAsync(x => x.Id == identity.ConnectionId
                    && x.OwnerUserId == identity.OwnerUserId && x.RuntimeType == AgentRuntimeKind.OpenClaw, token);
                if (!owned) return Unknown("openclaw_binding_not_found");
                var binding = await db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleOrDefaultAsync(x =>
                    x.OwnerUserId == identity.OwnerUserId && x.RuntimeConnectionId == identity.ConnectionId
                    && x.ExecutionId == identity.ExecutionId, token);
                if (binding is null) return Unknown("openclaw_binding_not_found");
                if (binding.Status == "OutcomeUnknown") return Unknown("openclaw_outcome_unknown");
                if (string.IsNullOrWhiteSpace(binding.UpstreamRunId) || binding.UpstreamRunId.Length > 256)
                    return Unknown("openclaw_binding_invalid");
                if (binding.Status == "Accepted") return new AgentRuntimeStartResult(AgentRuntimeExecutionState.Submitted,
                    AgentRuntimeDispatchEvidence.TransportAccepted, binding.UpstreamRunId, null, null, null, null);
                if (binding.Status != "Terminal" || binding.ResultJson is null) return Unknown("openclaw_binding_invalid");
                var result = JsonSerializer.Deserialize<AgentRuntimeStatusResult>(binding.ResultJson);
                if (result is null || result.State is not (AgentRuntimeExecutionState.Succeeded or AgentRuntimeExecutionState.Failed
                    or AgentRuntimeExecutionState.Cancelled or AgentRuntimeExecutionState.TimedOut or AgentRuntimeExecutionState.Ambiguous)
                    || result.Output?.Length > 4000 || result.SafeErrorCode?.Length > 128 || result.SafeError?.Length > 1000)
                    return Unknown("openclaw_binding_invalid");
                return new AgentRuntimeStartResult(result.State, AgentRuntimeDispatchEvidence.TransportAccepted,
                    binding.UpstreamRunId, result.Output, result.SafeErrorCode, result.SafeError, null);
            }, cancellationToken);
        }
        catch (Exception e) when (e is OpenClawTransportException or OperationCanceledException or JsonException)
        { return Unknown("openclaw_recovery_store_unavailable"); }
    }

    public async Task<AgentRuntimeStartResult> ObserveAsync(OpenClawRecoveryIdentity identity, string expectedUpstreamId, CancellationToken cancellationToken)
    {
        var saved = await ReadAsync(identity, cancellationToken);
        if (saved.ExternalExecutionId is null) return saved;
        if (!string.Equals(saved.ExternalExecutionId, expectedUpstreamId, StringComparison.Ordinal))
            return Unknown("openclaw_recovery_id_conflict");
        if (saved.State is not (AgentRuntimeExecutionState.Submitted or AgentRuntimeExecutionState.Running)) return saved;
        var observed = await runtime.ObserveAsync(identity.OwnerUserId, identity.ConnectionId, identity.ExecutionId, cancellationToken);
        return saved with
        {
            State = observed.State,
            Output = observed.Output,
            SafeErrorCode = observed.SafeErrorCode,
            SafeError = observed.SafeError,
            NextPollAt = observed.NextPollAt
        };
    }

    private static AgentRuntimeStartResult Unknown(string code) => new(AgentRuntimeExecutionState.Ambiguous,
        AgentRuntimeDispatchEvidence.OutcomeUnknown, null, null, code,
        "OpenClaw execution history cannot be safely recovered; new dispatch is prohibited.", null);
}
