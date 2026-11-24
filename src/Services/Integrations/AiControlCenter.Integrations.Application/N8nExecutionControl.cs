using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public sealed record N8nExecutionAccess(bool Enabled, string Code, DateTimeOffset? ApprovedAt = null);

public interface IN8nExecutionControl
{
    Task<N8nExecutionAccess> GetAsync(AgentRuntimeConnection connection, CancellationToken token);
    // Called only by the AdminOnly, PasswordChanged endpoint, within the caller's own owner scope.
    Task<N8nExecutionAccess> SetAsync(Guid owner, Guid connectionId, uint expectedVersion,
        bool enabled, CancellationToken token);
    Task<AgentRuntimeStartResult> DispatchAsync(AgentRuntimeConnection connection,
        Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch, CancellationToken token);
}

public sealed class N8nExecutionControlException(string code, string safeMessage)
    : InvalidOperationException(safeMessage)
{
    public string Code { get; } = code;
}
