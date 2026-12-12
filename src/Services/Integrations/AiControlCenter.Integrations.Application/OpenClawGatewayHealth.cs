using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public sealed record OpenClawGatewayAvailability(string State, DateTimeOffset? CheckedAt, string Code);

public interface IOpenClawGatewayHealth
{
    Task<AgentRuntimeHealth> CheckAsync(AgentRuntimeConnection connection, CancellationToken token);
    // Storage only. Listing connections must never connect to the Gateway.
    Task<OpenClawGatewayAvailability> ReadAsync(AgentRuntimeConnection connection, CancellationToken token);
}
