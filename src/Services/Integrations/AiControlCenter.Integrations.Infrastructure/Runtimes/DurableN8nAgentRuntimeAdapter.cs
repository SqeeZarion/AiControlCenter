using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

// The only N8n adapter registered for production resolution. The transport itself is not an admission gate.
internal sealed class DurableN8nAgentRuntimeAdapter(N8nAgentRuntimeAdapter transport,
    IN8nDispatchAdmission admission) : IAgentRuntimeAdapter
{
    public AgentRuntimeKind RuntimeType => AgentRuntimeKind.N8n;
    public Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken) => transport.GetCapabilitiesAsync(connection, secret, cancellationToken);
    public Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken) => transport.GetHealthAsync(connection, secret, cancellationToken);
    public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken cancellationToken) => admission.ExecuteAsync(connection,
            request, token => transport.StartAsync(connection, secret, request, token), cancellationToken);
    public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, CancellationToken cancellationToken) => transport.GetStatusAsync(connection,
            secret, externalExecutionId, cancellationToken);
    public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) => transport.CancelAsync(
            connection, secret, externalExecutionId, idempotencyKey, cancellationToken);
}
