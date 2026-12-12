using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public sealed record OpenClawRecoveryIdentity(Guid OwnerUserId, Guid ConnectionId, Guid ExecutionId, AgentRuntimeKind RuntimeType);

// Internal authenticated gRPC only; deliberately separate from IAgentRuntimeAdapter/new-dispatch gates.
public interface IOpenClawExecutionRecovery
{
    Task<AgentRuntimeStartResult> ReadAsync(OpenClawRecoveryIdentity identity, CancellationToken cancellationToken);
    Task<AgentRuntimeStartResult> ObserveAsync(OpenClawRecoveryIdentity identity, string expectedUpstreamId, CancellationToken cancellationToken);
}
