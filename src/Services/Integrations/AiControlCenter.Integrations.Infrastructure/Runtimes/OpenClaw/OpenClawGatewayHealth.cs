using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal sealed record OpenClawGatewayHealthOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

// A signed protocol-v4 connect handshake proves only authenticated Gateway reachability.
// No agent/agent.wait/health RPC, model, tools or administrative RPC is sent.
internal sealed class OpenClawGatewayHealth(IServiceScopeFactory scopes, IOpenClawRuntimeCredentials credentials,
    IOpenClawSessionFactory sessions, TimeProvider clock, OpenClawGatewayHealthOptions options)
    : OpenClawDatabase(scopes), IOpenClawGatewayHealth
{
    public async Task<AgentRuntimeHealth> CheckAsync(AgentRuntimeConnection connection, CancellationToken token)
    {
        int? revision = null, version = null;
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > TimeSpan.FromSeconds(10))
            return Result(false, "openclaw_gateway_not_checked");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(options.Timeout); // One deadline includes credentials, connect, handshake and disposal.
        try
        {
            var loaded = await credentials.LoadAsync(connection.OwnerUserId, connection.Id, null, null, deadline.Token);
            if (!loaded.Material.DeviceTokenOnly)
                return Result(false, "openclaw_gateway_credentials_required");
            if (loaded.Connection.ConfigurationRevision != connection.ConfigurationRevision
                || OpenClawEndpoint.ConfigurationHash(loaded.Connection) != OpenClawEndpoint.ConfigurationHash(connection))
                return Result(false, "openclaw_gateway_check_stale");
            revision = loaded.Connection.ConfigurationRevision;
            version = loaded.Version;
            await using (await sessions.ConnectAsync(loaded.Connection, loaded.Material, deadline.Token)) { }
            deadline.Token.ThrowIfCancellationRequested();
            return Result(true, "openclaw_gateway_available");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return Result(false, "openclaw_gateway_timeout"); }
        catch (OpenClawTransportException error)
        {
            return Result(false, error.Code switch
            {
                "openclaw_credentials_unavailable" or "openclaw_credentials_invalid" or "openclaw_connection_not_found"
                    => "openclaw_gateway_credentials_required",
                "openclaw_store_unavailable" => "openclaw_gateway_state_unavailable",
                "openclaw_connect_timeout" or "openclaw_handshake_timeout" => "openclaw_gateway_timeout",
                _ => "openclaw_gateway_unavailable",
            });
        }
        catch (OpenClawConnectionException) { return Result(false, "openclaw_gateway_not_checked"); }

        AgentRuntimeHealth Result(bool available, string code) => new(available, code,
            null, clock.GetUtcNow(), revision, version);
    }

    public async Task<OpenClawGatewayAvailability> ReadAsync(AgentRuntimeConnection connection, CancellationToken token)
    {
        try
        {
            return await Database(async (db, ct) =>
            {
                var latest = await db.Set<OpenClawDeviceCredential>().AsNoTracking()
                    .Where(x => x.OwnerUserId == connection.OwnerUserId && x.RuntimeConnectionId == connection.Id)
                    .OrderByDescending(x => x.CredentialVersion).FirstOrDefaultAsync(ct);
                if (connection.Status == AgentRuntimeConnectionStatus.Revoked || connection.LastHealthCheckAt is null
                    || connection.GatewayHealthProfileRevision != connection.ConfigurationRevision
                    || latest is null || latest.RevokedAt is not null
                    || latest.ProfileRevision != connection.ConfigurationRevision
                    || latest.EndpointHash != OpenClawEndpoint.ConfigurationHash(connection)
                    || latest.CredentialVersion != connection.GatewayHealthCredentialVersion)
                    return Unknown("openclaw_gateway_not_checked");
                return connection.LastSafeErrorCode switch
                {
                    "openclaw_gateway_available" => new("Available", connection.LastHealthCheckAt, "openclaw_gateway_available"),
                    "openclaw_gateway_unavailable" or "openclaw_gateway_timeout" => new("Unavailable", connection.LastHealthCheckAt, connection.LastSafeErrorCode),
                    _ => Unknown("openclaw_gateway_not_checked"),
                };
            }, token);
        }
        catch (OpenClawTransportException) { return Unknown("openclaw_gateway_state_unavailable"); }
        catch (OpenClawConnectionException) { return Unknown("openclaw_gateway_not_checked"); }
    }
    private static OpenClawGatewayAvailability Unknown(string code) => new("NotChecked", null, code);
}
