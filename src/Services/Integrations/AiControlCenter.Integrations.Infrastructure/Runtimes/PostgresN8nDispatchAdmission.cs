using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal sealed class PostgresN8nDispatchAdmission(IServiceScopeFactory scopes, TimeProvider timeProvider)
    : IN8nDispatchAdmission
{
    public async Task<AgentRuntimeStartResult> ExecuteAsync(AgentRuntimeConnection connection,
        AgentRuntimeStartRequest request, Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch,
        CancellationToken cancellationToken)
    {
        // Do not let a caller's ambient transaction defer/roll back the admission commit after HTTP.
        using var independentCommit = new TransactionScope(TransactionScopeOption.Suppress,
            TransactionScopeAsyncFlowOption.Enabled);
        if (request.OwnerUserId != connection.OwnerUserId || request.OwnerUserId == Guid.Empty
            || connection.RuntimeType != AgentRuntimeKind.N8n
            || string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 160
            || request.CallbackUrl is not null || request.CallbackToken is not null
            || request.CallbackCorrelationId is not null && (!N8nAsyncContract.IsAsync(connection)
                || request.CallbackCorrelationId == Guid.Empty || request.ExecutionId is null || request.ExecutionId == Guid.Empty))
            return new(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted,
                null, null, "n8n_admission_invalid", "Invalid n8n admission binding.", null);

        // Hash the full immutable execution context, not only the prompt. No secret/input is persisted.
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1,
            connection.Id,
            connection.OwnerUserId,
            connection.Endpoint,
            connection.ConfigurationJson,
            connection.SecretVersion,
            request.RunId,
            request.StepSequence,
            request.OperationId,
            request.CorrelationId,
            request.IdempotencyKey,
            request.Input,
            request.SystemPrompt,
            deadline = request.DeadlineAt.ToUniversalTime(),
        })));
        if (N8nAsyncContract.IsAsync(connection))
            hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { hash, request.CallbackCorrelationId, request.ExecutionId, request.CallbackKeyReference, request.CallbackKeyVersion })));
        var claim = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        int inserted;
        // Separate short-lived contexts/transactions: admission commits BEFORE the HTTP callback.
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integrations.n8n_dispatch_admissions
                    (owner_user_id, runtime_connection_id, idempotency_key, request_hash,
                     claim_token, status, created_at)
                VALUES ({request.OwnerUserId}, {connection.Id}, {request.IdempotencyKey}, {hash},
                        {claim}, 'OutcomeUnknown', {now})
                ON CONFLICT (owner_user_id, runtime_connection_id, idempotency_key) DO NOTHING
                """, cancellationToken);
        }
        if (inserted == 0)
        {
            // A bounded read-only reconciliation wait; never re-acquire or steal the dispatch claim.
            var started = timeProvider.GetTimestamp();
            while (true)
            {
                await using var scope = scopes.CreateAsyncScope();
                var record = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                    .Set<N8nDispatchAdmission>().AsNoTracking().SingleAsync(x =>
                        x.OwnerUserId == request.OwnerUserId && x.RuntimeConnectionId == connection.Id
                        && x.IdempotencyKey == request.IdempotencyKey, cancellationToken);
                if (!string.Equals(record.RequestHash, hash, StringComparison.Ordinal))
                    return new(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted,
                        null, null, "n8n_idempotency_conflict", "The idempotency key is bound to different content.", null);
                if (record.ResultJson is not null)
                    return JsonSerializer.Deserialize<AgentRuntimeStartResult>(record.ResultJson)
                        ?? Unknown();
                // Cover the transport's 15-second bound plus result persistence, without redispatch.
                if (timeProvider.GetElapsedTime(started) >= TimeSpan.FromSeconds(20)) return Unknown();
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken);
            }
        }

        AgentRuntimeStartResult result;
        try { result = await dispatch(cancellationToken); }
        catch (Exception)
        {
            // No raw exception/output: even cancellation or a crash after acceptance is NOT safe to retry.
            result = Unknown();
        }
        using var persistenceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var json = JsonSerializer.Serialize(result);
            var status = result.State == AgentRuntimeExecutionState.Ambiguous ? "Ambiguous" : "Completed";
            var completed = timeProvider.GetUtcNow();
            var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE integrations.n8n_dispatch_admissions
                SET result_json = CAST({json} AS jsonb), status = {status}, completed_at = {completed}
                WHERE owner_user_id = {request.OwnerUserId} AND runtime_connection_id = {connection.Id}
                  AND idempotency_key = {request.IdempotencyKey} AND claim_token = {claim}
                  AND result_json IS NULL
                """, persistenceTimeout.Token);
            if (updated != 1) throw new InvalidOperationException("The n8n admission result could not be committed.");
        }
        return result;
    }

    private static AgentRuntimeStartResult Unknown() => new(AgentRuntimeExecutionState.Ambiguous,
        AgentRuntimeDispatchEvidence.OutcomeUnknown, null, null, "n8n_dispatch_outcome_unknown",
        "The dispatch may have reached n8n. Retry, fallback and Resume are blocked.", null);
}
