using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

// Administrative consent remains independent of the default-off execution feature.
// New dispatch atomically checks this consent and commits its durable binding under the same locks.
internal sealed class PostgresOpenClawExecutionControl(IServiceScopeFactory scopes, AgentRuntimeEndpointPolicy endpoints,
    IProviderCredentialProtector protector, TimeProvider clock, IOptions<OpenClawExecutionOptions>? options = null)
    : OpenClawDatabase(scopes), IOpenClawExecutionControl, IOpenClawControlledAdmission
{
    public async Task<bool> ClaimAsync(OpenClawExecutionBinding binding, CancellationToken token)
    {
        if (options?.Value.Enabled != true) throw new OpenClawTransportException("openclaw_execution_disabled");
        try
        {
            return await Database(async (db, ct) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
            var current = await Lock(db, binding.OwnerUserId, binding.RuntimeConnectionId, ct);
            var grant = await Grant(db, binding.OwnerUserId, binding.RuntimeConnectionId, ct);
            if (grant is null || grant.RevokedAt is not null)
                throw new OpenClawTransportException("openclaw_approval_required");
            var permission = await Check(db, current, grant, ct);
            if (!permission.Approved || current.ConfigurationRevision != grant.ProfileRevision
                || binding.CredentialVersion != grant.CredentialVersion || binding.EndpointHash != grant.ConfigurationHash)
                throw new OpenClawTransportException("openclaw_approval_stale");
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integrations.openclaw_execution_bindings
                ("OwnerUserId", "RuntimeConnectionId", "ExecutionId", "IdempotencyKey", "RequestHash", "EndpointHash",
                 "CredentialVersion", "ClaimToken", "Status", "CreatedAt")
                VALUES ({binding.OwnerUserId}, {binding.RuntimeConnectionId}, {binding.ExecutionId}, {binding.IdempotencyKey},
                  {binding.RequestHash}, {binding.EndpointHash}, {binding.CredentialVersion}, {binding.ClaimToken}, 'OutcomeUnknown', {binding.CreatedAt})
                ON CONFLICT DO NOTHING
                """, ct);
            // This commit is admission. Revoke committed later cannot undo an already admitted request.
            await transaction.CommitAsync(ct);
            return count == 1;
        }, token);
        }
        catch (OpenClawConnectionException error) { throw new OpenClawTransportException(error.Code); }
        catch (KeyNotFoundException) { throw new OpenClawTransportException("openclaw_connection_not_found"); }
    }
    public async Task<OpenClawExecutionAccess> GetAsync(Guid owner, Guid connection, CancellationToken token)
    {
        try
        {
            return await Database(async (db, ct) =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
                var current = await Lock(db, owner, connection, ct);
                var grant = await Grant(db, owner, connection, ct);
                OpenClawExecutionAccess result = grant is null ? new(false, "openclaw_approval_required")
                    : grant.RevokedAt is not null ? Permission(grant, false, "openclaw_approval_revoked")
                    : await Check(db, current, grant, ct);
                await transaction.CommitAsync(ct);
                return result;
            }, token);
        }
        catch (OpenClawTransportException) { return new(false, "openclaw_approval_store_unavailable"); }
        catch (OpenClawConnectionException error) { return new(false, error.Code); }
    }

    public async Task<OpenClawExecutionAccess> SetAsync(Guid owner, Guid connection, bool enabled, CancellationToken token)
    {
        try
        {
            return await Database(async (db, ct) =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                // Same lock as profile changes and verified credential INSERT; never held across WSS.
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
                var current = await Lock(db, owner, connection, ct);
                var grant = await Grant(db, owner, connection, ct);
                if (enabled)
                {
                    var credential = await ConfirmedCredential(db, current, ct);
                    var hash = OpenClawEndpoint.ConfigurationHash(current);
                    if (grant is null)
                    {
                        grant = OpenClawExecutionGrant.Approve(owner, connection, current.ConfigurationRevision,
                            credential.CredentialVersion, hash, clock.GetUtcNow());
                        db.Add(grant);
                    }
                    else grant.Renew(current.ConfigurationRevision, credential.CredentialVersion, hash, clock.GetUtcNow());
                }
                else grant?.Revoke(clock.GetUtcNow());
                await db.SaveChangesAsync(ct);
                if (grant is not null) await db.Entry(grant).ReloadAsync(ct);
                await transaction.CommitAsync(ct);
                return grant is null ? new(false, "openclaw_approval_revoked")
                    : Permission(grant, enabled, enabled ? "openclaw_approval_recorded_dispatch_unsupported" : "openclaw_approval_revoked");
            }, token);
        }
        catch (OpenClawTransportException) { throw new OpenClawConnectionException("openclaw_approval_store_unavailable", 503); }
    }

    private async Task<OpenClawExecutionAccess> Check(IntegrationsDbContext db, AgentRuntimeConnection current,
        OpenClawExecutionGrant grant, CancellationToken token)
    {
        if (grant.ProfileRevision != current.ConfigurationRevision || grant.ConfigurationHash != OpenClawEndpoint.ConfigurationHash(current))
            return Permission(grant, false, "openclaw_approval_stale");
        var credential = await ConfirmedCredential(db, current, token);
        return grant.CredentialVersion == credential.CredentialVersion
            ? Permission(grant, true, "openclaw_approval_recorded_dispatch_unsupported")
            : Permission(grant, false, "openclaw_approval_stale");
    }

    private async Task<OpenClawDeviceCredential> ConfirmedCredential(IntegrationsDbContext db, AgentRuntimeConnection current,
        CancellationToken token)
    {
        OpenClawProfileConfiguration.Parse(current.ConfigurationJson);
        try { OpenClawEndpoint.Validate(current, endpoints); }
        catch (OpenClawTransportException) { throw new OpenClawConnectionException("openclaw_approval_profile_invalid"); }
        // Imports take the connection lock; also serialize with credential-row revocation.
        var credential = await db.Set<OpenClawDeviceCredential>().FromSqlInterpolated($"""
            SELECT * FROM integrations.openclaw_device_credentials
            WHERE "OwnerUserId"={current.OwnerUserId} AND "RuntimeConnectionId"={current.Id}
            ORDER BY "CredentialVersion" DESC LIMIT 1 FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(token);
        if (credential is null || credential.RevokedAt is not null || credential.ProfileRevision != current.ConfigurationRevision
            || credential.EndpointHash != OpenClawEndpoint.ConfigurationHash(current))
            throw new OpenClawConnectionException("openclaw_approval_credentials_unavailable");
        try
        {
            var material = JsonSerializer.Deserialize<OpenClawPairedMaterial>(protector.UnprotectRuntimeSecret(credential.ProtectedMaterial,
                new(AgentRuntimeKind.OpenClaw, current.OwnerUserId, current.Id, credential.CredentialVersion, credential.ProfileRevision)));
            if (material is null || !material.DeviceTokenOnly) throw new OpenClawTransportException("openclaw_credentials_unavailable");
            OpenClawCredentialStore.ValidateMaterial(material);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or OpenClawTransportException)
        { throw new OpenClawConnectionException("openclaw_approval_credentials_unavailable"); }
        return credential;
    }

    private static Task<OpenClawExecutionGrant?> Grant(IntegrationsDbContext db, Guid owner, Guid connection, CancellationToken token) =>
        db.Set<OpenClawExecutionGrant>().SingleOrDefaultAsync(x => x.OwnerUserId == owner && x.RuntimeConnectionId == connection, token);
    private static async Task<AgentRuntimeConnection> Lock(IntegrationsDbContext db, Guid owner, Guid connection, CancellationToken token) =>
        await db.AgentRuntimeConnections.FromSqlInterpolated($"""
            SELECT *, xmin FROM integrations.agent_runtime_connections WHERE id={connection} AND owner_user_id={owner}
            AND runtime_type='OpenClaw' AND status <> 'Revoked' FOR NO KEY UPDATE
            """).SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException("Runtime connection was not found.");

    private static OpenClawExecutionAccess Permission(OpenClawExecutionGrant grant, bool approved, string code) =>
        new(approved, code, grant.ProfileRevision, grant.CredentialVersion, grant.ApprovedAt, grant.RevokedAt);
}
