using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

// The only N8n adapter registered for production resolution. The transport itself is not an admission gate.
internal sealed class DurableN8nAgentRuntimeAdapter(N8nAgentRuntimeAdapter transport,
    IN8nDispatchAdmission admission, IN8nExecutionControl control) : IAgentRuntimeAdapter
{
    public AgentRuntimeKind RuntimeType => AgentRuntimeKind.N8n;
    public async Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken)
    {
        var capabilities = await transport.GetCapabilitiesAsync(connection, secret, cancellationToken);
        var permission = await control.GetAsync(connection, cancellationToken);
        return capabilities with
        {
            VerifiedContract = permission.Enabled,
            SupportsStart = capabilities.SupportsStart && permission.Enabled,
            ControlledExecutionEnabled = permission.Enabled,
            SafeReason = permission.Code,
            VerificationSource = permission.Enabled ? "Published workflow inspected against the embedded JWT contract; owner/connection grant" : capabilities.VerificationSource,
        };
    }
    public Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken) => transport.GetHealthAsync(connection, secret, cancellationToken);
    public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken cancellationToken) => control.DispatchAsync(connection,
            token => admission.ExecuteAsync(connection, request,
                innerToken => transport.StartAsync(connection, secret, request, innerToken), token), cancellationToken);
    public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, CancellationToken cancellationToken) => transport.GetStatusAsync(connection,
            secret, externalExecutionId, cancellationToken);
    public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) => transport.CancelAsync(
            connection, secret, externalExecutionId, idempotencyKey, cancellationToken);
}
