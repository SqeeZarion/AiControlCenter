using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public interface IN8nDispatchAdmission
{
    Task<AgentRuntimeStartResult> ExecuteAsync(AgentRuntimeConnection connection,
        AgentRuntimeStartRequest request, Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch,
        CancellationToken cancellationToken);
}
