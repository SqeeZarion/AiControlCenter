using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal sealed class PostgresN8nExecutionControl(IServiceScopeFactory scopes,
    N8nWorkflowVerifier verifier, TimeProvider clock, AgentRuntimeEndpointPolicy endpointPolicy) : IN8nExecutionControl
{
    public async Task<N8nExecutionAccess> GetAsync(AgentRuntimeConnection connection, CancellationToken token)
    {
        try
        {
            if (!verifier.IsConfigured(connection)) return new(false, "n8n_verification_not_configured");
            await using var scope = scopes.CreateAsyncScope();
            var grant = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                .Set<N8nExecutionGrant>().AsNoTracking().SingleOrDefaultAsync(x =>
                    x.OwnerUserId == connection.OwnerUserId && x.RuntimeConnectionId == connection.Id, token);
            return Permission(connection, grant);
        }
        catch (Exception error) when (StorageFailure(error)) { return new(false, "n8n_execution_store_unavailable"); }
    }

    public async Task<N8nExecutionAccess> SetAsync(Guid owner, Guid connectionId, uint expectedVersion,
        bool enabled, CancellationToken token)
    {
        using var independent = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '20s'", token);
            var connection = await LockAsync(db, owner, connectionId, token);
            if (connection.Version != expectedVersion) throw N8nWorkflowVerifier.Error("n8n_connection_changed");
            var existing = await db.Set<N8nExecutionGrant>().SingleOrDefaultAsync(x =>
                x.OwnerUserId == owner && x.RuntimeConnectionId == connectionId, token);
            if (enabled)
            {
                var verified = await verifier.VerifyAsync(connection, token);
                if (existing is not null) db.Remove(existing);
                await db.SaveChangesAsync(token);
                db.Add(N8nExecutionGrant.Approve(owner, connectionId, N8nWorkflowVerifier.Binding(connection),
                    verified.Hash, verified.Version, clock.GetUtcNow()));
            }
            else existing?.Revoke(clock.GetUtcNow());
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return new(enabled, enabled ? "n8n_controlled_execution_enabled" : "n8n_execution_disabled",
                enabled ? clock.GetUtcNow() : null);
        }
        catch (Exception error) when (StorageFailure(error) || error is IOException or HttpRequestException or JsonException)
        { throw N8nWorkflowVerifier.Error("n8n_execution_verification_unavailable"); }
    }

    public async Task<AgentRuntimeStartResult> DispatchAsync(AgentRuntimeConnection supplied,
        Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        token = deadline.Token;
        var mayHaveDispatched = false;
        using var independent = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '20s'", token);
            // NO KEY UPDATE serializes revoke/edit/grant against dispatch but permits the independently
            // committed admission's FK KEY SHARE lock. Keep it through the bounded HTTP dispatch.
            var current = await LockAsync(db, supplied.OwnerUserId, supplied.Id, token);
            endpointPolicy.Validate(current.Endpoint);
            if (N8nWorkflowVerifier.Binding(current) != N8nWorkflowVerifier.Binding(supplied))
                return Denied("n8n_connection_changed");
            var grant = await db.Set<N8nExecutionGrant>().AsNoTracking().SingleOrDefaultAsync(x =>
                x.OwnerUserId == current.OwnerUserId && x.RuntimeConnectionId == current.Id, token);
            var permission = Permission(current, grant);
            if (!permission.Enabled) return Denied(permission.Code);
            var verification = await verifier.VerifyAsync(current, token);
            if (verification.Version != grant!.PublishedVersionId || verification.Hash != grant.WorkflowHash)
                return Denied("n8n_published_workflow_changed");
            // Admission storage must be usable before marking the call as possibly dispatched.
            _ = await db.Set<N8nDispatchAdmission>().AsNoTracking().Take(1).CountAsync(token);
            mayHaveDispatched = true;
            var result = await dispatch(token); // durable admission commits in its own scope BEFORE HTTP
            await transaction.CommitAsync(CancellationToken.None);
            return result;
        }
        catch (N8nExecutionControlException error) when (!mayHaveDispatched) { return Denied(error.Code); }
        catch (KeyNotFoundException) when (!mayHaveDispatched) { return Denied("n8n_execution_disabled"); }
        catch (Exception error) when (StorageFailure(error) || error is IOException or HttpRequestException
            or JsonException or OperationCanceledException or ArgumentException)
        {
            return mayHaveDispatched
                ? new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
                    null, null, "n8n_dispatch_outcome_unknown", "The n8n outcome is unknown; retry, fallback and Resume are blocked.", null)
                : Denied("n8n_execution_store_or_verification_unavailable");
        }
        catch (Exception) when (mayHaveDispatched)
        {
            // Never let an unexpected admission/result-persistence failure escape as a retryable
            // gRPC FailedPrecondition after the HTTP boundary may already have been crossed.
            return new(AgentRuntimeExecutionState.Ambiguous, AgentRuntimeDispatchEvidence.OutcomeUnknown,
                null, null, "n8n_dispatch_outcome_unknown", "The n8n outcome is unknown; retry, fallback and Resume are blocked.", null);
        }
    }

    private static N8nExecutionAccess Permission(AgentRuntimeConnection connection, N8nExecutionGrant? grant) =>
        grant is not null && grant.RevokedAt is null && connection.Status != AgentRuntimeConnectionStatus.Revoked
            && grant.WorkflowHash == N8nWorkflowVerifier.ExpectedHashFor(connection)
            && grant.ConfigurationHash == N8nWorkflowVerifier.Binding(connection)
                ? new(true, "n8n_controlled_execution_enabled", grant.ApprovedAt)
                : new(false, "n8n_execution_disabled_or_configuration_changed");

    private static async Task<AgentRuntimeConnection> LockAsync(IntegrationsDbContext db, Guid owner, Guid id, CancellationToken token) =>
        await db.AgentRuntimeConnections.FromSqlInterpolated($"""
            SELECT *, xmin FROM integrations.agent_runtime_connections WHERE id={id} AND owner_user_id={owner}
              AND runtime_type='N8n' AND status <> 'Revoked' FOR NO KEY UPDATE
            """).SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException("Runtime connection was not found.");

    private static bool StorageFailure(Exception error) => error is DbException or DbUpdateException or TimeoutException
        || error is InvalidOperationException { InnerException: DbException or TimeoutException };
    private static AgentRuntimeStartResult Denied(string code) => new(AgentRuntimeExecutionState.Failed,
        AgentRuntimeDispatchEvidence.NotStarted, null, null, code, "n8n dispatch is blocked by execution control.", null);
}
