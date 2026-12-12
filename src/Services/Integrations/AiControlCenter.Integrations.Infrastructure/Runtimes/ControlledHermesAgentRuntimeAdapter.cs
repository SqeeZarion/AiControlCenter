using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal sealed class ControlledHermesAgentRuntimeAdapter(HermesAgentRuntimeAdapter transport,
    IHermesExecutionControl control) : IAgentRuntimeAdapter
{
    public AgentRuntimeKind RuntimeType => AgentRuntimeKind.Hermes;
    public async Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
        string? secret, CancellationToken cancellationToken)
    {
        var permission = await control.GetAsync(connection, cancellationToken);
        var capabilities = await transport.GetCapabilitiesAsync(connection, secret, cancellationToken);
        return capabilities with
        {
            VerifiedContract = false,
            Experimental = true,
            SupportsStart = capabilities.SupportsStart && permission.Enabled,
            ControlledExecutionEnabled = permission.Enabled,
            SafeReason = permission.Code,
        };
    }
    public Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret,
        CancellationToken cancellationToken) => transport.GetHealthAsync(connection, secret, cancellationToken);
    public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
        AgentRuntimeStartRequest request, CancellationToken cancellationToken) => control.DispatchAsync(connection,
            token => transport.StartAsync(connection, secret, request, token), cancellationToken);
    public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, CancellationToken cancellationToken) => transport.GetStatusAsync(connection,
            secret, externalExecutionId, cancellationToken);
    public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
        string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) => transport.CancelAsync(
            connection, secret, externalExecutionId, idempotencyKey, cancellationToken);
}
