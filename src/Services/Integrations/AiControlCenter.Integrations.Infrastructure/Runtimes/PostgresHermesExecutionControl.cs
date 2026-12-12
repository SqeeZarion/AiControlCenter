using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal sealed class PostgresHermesExecutionControl(IServiceScopeFactory scopes, TimeProvider clock,
    AgentRuntimeEndpointPolicy endpoints, HermesAgentRuntimeAdapter transport,
    IProviderCredentialProtector protector) : IHermesExecutionControl
{
    internal static string Binding(AgentRuntimeConnection connection) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            connection.OwnerUserId,
            connection.Id,
            connection.RuntimeType,
            connection.Endpoint,
            connection.ConfigurationJson,
            connection.ConfigurationRevision,
            connection.SecretVersion,
        })));

    public async Task<HermesExecutionAccess> GetAsync(AgentRuntimeConnection connection, CancellationToken token)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var grant = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                .Set<HermesExecutionGrant>().AsNoTracking().SingleOrDefaultAsync(x =>
                    x.OwnerUserId == connection.OwnerUserId && x.RuntimeConnectionId == connection.Id, token);
            return Permission(connection, grant);
        }
        catch (Exception error) when (StorageFailure(error)) { return new(false, "hermes_execution_store_unavailable"); }
    }

    public async Task<HermesExecutionAccess> SetAsync(Guid owner, Guid connectionId, uint expectedVersion,
        bool enabled, CancellationToken token)
    {
        using var independent = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(deadline.Token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '10s'", deadline.Token);
            var connection = await LockAsync(db, owner, connectionId, deadline.Token);
            if (connection.Version != expectedVersion) throw new HermesExecutionControlException("hermes_connection_changed");
            var existing = await db.Set<HermesExecutionGrant>().SingleOrDefaultAsync(x =>
                x.OwnerUserId == owner && x.RuntimeConnectionId == connectionId, deadline.Token);
            if (enabled)
            {
                endpoints.Validate(connection.Endpoint);
                var secret = connection.ProtectedSecret is null ? null : protector.UnprotectRuntimeSecret(
                    connection.ProtectedSecret, new(connection.RuntimeType, owner, connectionId, connection.SecretVersion));
                var capabilities = await transport.GetCapabilitiesAsync(connection, secret, deadline.Token);
                var health = await transport.GetHealthAsync(connection, secret, deadline.Token);
                if (!capabilities.Configured || !capabilities.SupportsStart || !capabilities.SupportsPolling || !health.Healthy)
                    throw new HermesExecutionControlException("hermes_runtime_unavailable");
                if (existing is not null) db.Remove(existing);
                await db.SaveChangesAsync(deadline.Token);
                db.Add(HermesExecutionGrant.Approve(owner, connectionId, Binding(connection), clock.GetUtcNow()));
                connection.MarkHealth(AgentRuntimeConnectionStatus.Healthy, null, null, clock.GetUtcNow());
            }
            else existing?.Revoke(clock.GetUtcNow());
            await db.SaveChangesAsync(deadline.Token);
            await transaction.CommitAsync(deadline.Token);
            return new(enabled, enabled ? "hermes_controlled_execution_enabled" : "hermes_execution_disabled",
                enabled ? clock.GetUtcNow() : null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new HermesExecutionControlException("hermes_execution_approval_timeout"); }
        catch (Exception error) when (StorageFailure(error))
        { throw new HermesExecutionControlException("hermes_execution_store_unavailable"); }
    }

    public async Task<AgentRuntimeStartResult> DispatchAsync(AgentRuntimeConnection supplied,
        Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch, CancellationToken token)
    {
        using var independent = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var entered = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(deadline.Token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '10s'", deadline.Token);
            // Committed revoke wins unless dispatch already holds this row lock and passed permission.
            // Keep the lock through the bounded Start response; no new retry/admission semantics are claimed.
            var current = await LockAsync(db, supplied.OwnerUserId, supplied.Id, deadline.Token);
            endpoints.Validate(current.Endpoint);
            if (Binding(current) != Binding(supplied)) return Denied("hermes_connection_changed");
            var grant = await db.Set<HermesExecutionGrant>().AsNoTracking().SingleOrDefaultAsync(x =>
                x.OwnerUserId == current.OwnerUserId && x.RuntimeConnectionId == current.Id, deadline.Token);
            var permission = Permission(current, grant);
            if (!permission.Enabled) return Denied(permission.Code);
            entered = true;
            var result = await dispatch(deadline.Token);
            await transaction.CommitAsync(CancellationToken.None);
            return result;
        }
        catch (KeyNotFoundException) when (!entered) { return Denied("hermes_execution_disabled"); }
        catch (Exception error) when (entered || StorageFailure(error) || error is OperationCanceledException or ArgumentException)
        {
            return entered
                ? new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
                    null, null, "hermes_dispatch_outcome_unknown", "Hermes outcome is unknown; redispatch is blocked.", null)
                : Denied("hermes_execution_store_unavailable");
        }
    }

    private static HermesExecutionAccess Permission(AgentRuntimeConnection connection, HermesExecutionGrant? grant) =>
        connection.RuntimeType == AgentRuntimeKind.Hermes && connection.Status != AgentRuntimeConnectionStatus.Revoked
            && grant is not null && grant.RevokedAt is null && grant.ConfigurationHash == Binding(connection)
                ? new(true, "hermes_controlled_execution_enabled", grant.ApprovedAt)
                : new(false, "hermes_execution_disabled_or_configuration_changed");
    private static async Task<AgentRuntimeConnection> LockAsync(IntegrationsDbContext db, Guid owner, Guid id,
        CancellationToken token) => await db.AgentRuntimeConnections.FromSqlInterpolated($"""
            SELECT *, xmin FROM integrations.agent_runtime_connections WHERE id={id} AND owner_user_id={owner}
              AND runtime_type='Hermes' AND status <> 'Revoked' FOR NO KEY UPDATE
            """).SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException("Runtime connection was not found.");
    private static bool StorageFailure(Exception error) => error is DbException or DbUpdateException or TimeoutException
        || error is InvalidOperationException { InnerException: DbException or TimeoutException };
    private static AgentRuntimeStartResult Denied(string code) => new(AgentRuntimeExecutionState.Failed,
        AgentRuntimeDispatchEvidence.NotStarted, null, null, code, "Hermes dispatch is blocked by execution control.", null);
}
