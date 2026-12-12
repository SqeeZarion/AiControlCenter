using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal abstract class OpenClawDatabase(IServiceScopeFactory scopes)
{
    protected async Task<T> Database<T>(Func<IntegrationsDbContext, CancellationToken, Task<T>> action, CancellationToken caller)
    {
        // A caller's rollback must never erase the pre-send tombstone.
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await using var scope = scopes.CreateAsyncScope();
        try { return await action(scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>(), deadline.Token); }
        catch (OpenClawTransportException) { throw; }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is DbUpdateException or NpgsqlException or OperationCanceledException or InvalidOperationException)
        { throw new OpenClawTransportException("openclaw_store_unavailable"); }
    }
    protected static Task<AgentRuntimeConnection?> Connection(IntegrationsDbContext db, Guid owner, Guid id, CancellationToken ct) =>
        db.AgentRuntimeConnections.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerUserId == owner && x.Id == id
            && x.RuntimeType == AgentRuntimeKind.OpenClaw && x.Status != AgentRuntimeConnectionStatus.Revoked, ct);
}

internal interface IOpenClawRuntimeCredentials
{
    Task<(AgentRuntimeConnection Connection, int Version, OpenClawPairedMaterial Material)> LoadAsync(
        Guid owner, Guid connection, int? version, string? expectedEndpointHash, CancellationToken token);
}

internal sealed class OpenClawCredentialStore(IServiceScopeFactory scopes, IProviderCredentialProtector protector,
    AgentRuntimeEndpointPolicy policy) : OpenClawDatabase(scopes), IOpenClawRuntimeCredentials
{
    internal static void ValidateMaterial(OpenClawPairedMaterial material)
    {
        byte[]? seed = null;
        try
        {
            seed = Convert.FromBase64String(material.PrivateSeedBase64);
            if (seed.Length != 32 || string.IsNullOrWhiteSpace(material.DeviceToken) || material.DeviceToken.Length > 4096
                || !material.Scopes.SequenceEqual(new[] { "operator.read", "operator.write" }))
                throw new OpenClawTransportException("openclaw_credentials_invalid");
        }
        catch (FormatException) { throw new OpenClawTransportException("openclaw_credentials_invalid"); }
        finally { if (seed is not null) CryptographicOperations.ZeroMemory(seed); }
    }
    // Internal onboarding boundary only: imports material paired OUTSIDE this application. No API/CLI fallback.
    public Task<int> ImportPairedAsync(Guid owner, Guid connectionId, int version, OpenClawPairedMaterial material, CancellationToken ct) =>
        Database(async (db, token) =>
        {
            ValidateMaterial(material);
            if (version < 1) throw new OpenClawTransportException("openclaw_credentials_invalid");
            var connection = await Connection(db, owner, connectionId, token)
                ?? throw new OpenClawTransportException("openclaw_connection_not_found");
            var endpoint = OpenClawEndpoint.Validate(connection, policy);
            var latest = await db.Set<OpenClawDeviceCredential>().Where(x => x.OwnerUserId == owner && x.RuntimeConnectionId == connectionId)
                .MaxAsync(x => (int?)x.CredentialVersion, token) ?? 0;
            if (version <= latest) throw new OpenClawTransportException("openclaw_credential_version_conflict");
            db.Add(new OpenClawDeviceCredential
            {
                OwnerUserId = owner,
                RuntimeConnectionId = connectionId,
                CredentialVersion = version,
                EndpointHash = endpoint.Hash,
                CreatedAt = DateTimeOffset.UtcNow,
                ProtectedMaterial = protector.ProtectRuntimeSecret(JsonSerializer.Serialize(material),
                    new(AgentRuntimeKind.OpenClaw, owner, connectionId, version))
            });
            await db.SaveChangesAsync(token);
            return version;
        }, ct);
    public Task<int> RevokeAsync(Guid owner, Guid connectionId, int version, CancellationToken ct) => Database((db, token) =>
        db.Set<OpenClawDeviceCredential>().Where(x => x.OwnerUserId == owner && x.RuntimeConnectionId == connectionId && x.CredentialVersion == version)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.RevokedAt, DateTimeOffset.UtcNow), token), ct);

    public Task<(AgentRuntimeConnection Connection, int Version, OpenClawPairedMaterial Material)> LoadAsync(
        Guid owner, Guid id, int? version, string? expectedEndpointHash, CancellationToken ct) => Database(async (db, token) =>
    {
        var connection = await Connection(db, owner, id, token) ?? throw new OpenClawTransportException("openclaw_connection_not_found");
        var endpoint = OpenClawEndpoint.Validate(connection, policy);
        var query = db.Set<OpenClawDeviceCredential>().AsNoTracking().Where(x => x.OwnerUserId == owner && x.RuntimeConnectionId == id);
        var credential = version.HasValue ? await query.SingleOrDefaultAsync(x => x.CredentialVersion == version, token)
            : await query.OrderByDescending(x => x.CredentialVersion).FirstOrDefaultAsync(token);
        if (credential is null || credential.RevokedAt is not null || credential.EndpointHash != endpoint.Hash
            || credential.ProfileRevision is { } revision && revision != connection.ConfigurationRevision
            || (expectedEndpointHash is not null && endpoint.Hash != expectedEndpointHash))
            throw new OpenClawTransportException("openclaw_credentials_unavailable");
        try
        {
            var material = JsonSerializer.Deserialize<OpenClawPairedMaterial>(protector.UnprotectRuntimeSecret(credential.ProtectedMaterial,
                new(AgentRuntimeKind.OpenClaw, owner, id, credential.CredentialVersion, credential.ProfileRevision)))
                ?? throw new OpenClawTransportException("openclaw_credentials_unavailable");
            ValidateMaterial(material);
            return (connection, credential.CredentialVersion, material);
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        { throw new OpenClawTransportException("openclaw_credentials_unavailable"); }
    }, ct);
}

internal interface IOpenClawExecutionStore
{
    Task<OpenClawExecutionBinding?> FindAsync(Guid owner, Guid connection, Guid execution, string key, CancellationToken ct);
    Task<bool> ClaimAsync(OpenClawExecutionBinding binding, CancellationToken ct);
    Task AcceptAsync(OpenClawExecutionBinding binding, string runId, CancellationToken ct);
    Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding binding, OpenClawObservation observation, CancellationToken ct);
}

internal sealed class OpenClawExecutionStore(IServiceScopeFactory scopes) : OpenClawDatabase(scopes), IOpenClawExecutionStore
{
    public Task<OpenClawExecutionBinding?> FindAsync(Guid owner, Guid connection, Guid execution, string key, CancellationToken ct) =>
        Database((db, token) => db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleOrDefaultAsync(x => x.OwnerUserId == owner
            && x.RuntimeConnectionId == connection && (x.ExecutionId == execution || x.IdempotencyKey == key), token), ct);

    public Task<bool> ClaimAsync(OpenClawExecutionBinding binding, CancellationToken ct) => Database(async (db, token) =>
    {
        var connection = await Connection(db, binding.OwnerUserId, binding.RuntimeConnectionId, token);
        if (connection is null)
            throw new OpenClawTransportException("openclaw_connection_not_found");
        var credential = await db.Set<OpenClawDeviceCredential>().AsNoTracking()
            .Where(x => x.OwnerUserId == binding.OwnerUserId && x.RuntimeConnectionId == binding.RuntimeConnectionId)
            .OrderByDescending(x => x.CredentialVersion).FirstOrDefaultAsync(token);
        if (credential is null || credential.RevokedAt is not null || credential.CredentialVersion != binding.CredentialVersion
            || credential.EndpointHash != binding.EndpointHash || OpenClawEndpoint.ConfigurationHash(connection) != binding.EndpointHash)
            throw new OpenClawTransportException("openclaw_credentials_unavailable");
        // ON CONFLICT waits for a concurrent transaction, then returns false. Never steal or expire a claim.
        var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integrations.openclaw_execution_bindings
            ("OwnerUserId", "RuntimeConnectionId", "ExecutionId", "IdempotencyKey", "RequestHash", "EndpointHash",
             "CredentialVersion", "ClaimToken", "Status", "CreatedAt")
            VALUES ({binding.OwnerUserId}, {binding.RuntimeConnectionId}, {binding.ExecutionId}, {binding.IdempotencyKey},
              {binding.RequestHash}, {binding.EndpointHash}, {binding.CredentialVersion}, {binding.ClaimToken}, 'OutcomeUnknown', {binding.CreatedAt})
            ON CONFLICT DO NOTHING
            """, token);
        return count == 1;
    }, ct);

    public Task AcceptAsync(OpenClawExecutionBinding binding, string runId, CancellationToken ct) => Database(async (db, token) =>
    {
        var count = await db.Set<OpenClawExecutionBinding>().Where(x => x.OwnerUserId == binding.OwnerUserId
            && x.RuntimeConnectionId == binding.RuntimeConnectionId && x.ExecutionId == binding.ExecutionId
            && x.ClaimToken == binding.ClaimToken && x.Status == "OutcomeUnknown" && x.UpstreamRunId == null)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.UpstreamRunId, runId).SetProperty(p => p.Status, "Accepted")
                .SetProperty(p => p.UpdatedAt, DateTimeOffset.UtcNow), token);
        if (count != 1) throw new OpenClawTransportException("openclaw_acceptance_not_persisted");
        return count;
    }, ct);

    public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding binding, OpenClawObservation observation, CancellationToken ct) =>
        Database(async (db, token) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", token);
            var current = await db.Set<OpenClawExecutionBinding>().FromSqlInterpolated($"""
                SELECT * FROM integrations.openclaw_execution_bindings WHERE "OwnerUserId" = {binding.OwnerUserId}
                AND "RuntimeConnectionId" = {binding.RuntimeConnectionId} AND "ExecutionId" = {binding.ExecutionId} FOR UPDATE
                """).SingleAsync(token);
            if (current.Status != "Terminal")
            {
                if (current.UpstreamRunId != binding.UpstreamRunId || current.UpstreamRunId is null
                    || (current.ReceiptTurnId is not null && current.ReceiptTurnId != observation.TurnId))
                    throw new OpenClawTransportException("openclaw_receipt_mismatch");
                current.Status = "Terminal";
                current.ReceiptTurnId = observation.TurnId;
                current.ResultJson = JsonSerializer.Serialize(observation.Result);
                current.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(token);
            }
            await transaction.CommitAsync(token);
            return current;
        }, ct);
}
