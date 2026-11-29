using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public sealed record HermesExecutionAccess(bool Enabled, string Code, DateTimeOffset? ApprovedAt = null);

public interface IHermesExecutionControl
{
    Task<HermesExecutionAccess> GetAsync(AgentRuntimeConnection connection, CancellationToken token);
    Task<HermesExecutionAccess> SetAsync(Guid owner, Guid connectionId, uint expectedVersion,
        bool enabled, CancellationToken token);
    Task<AgentRuntimeStartResult> DispatchAsync(AgentRuntimeConnection connection,
        Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch, CancellationToken token);
}

public sealed class HermesExecutionControlException(string code)
    : InvalidOperationException("Hermes execution requires an owner-scoped Admin approval for the current configuration.")
{
    public string Code { get; } = code;
}
