using AiControlCenter.Orchestrator.Domain;

namespace AiControlCenter.Orchestrator.Application;

public sealed record N8nCallbackEvent(string ContractVersion, Guid CallbackCorrelationId,
    Guid ExecutionId, Guid ConnectionId, string EventId, string UpstreamExecutionId, string Status, string? Output);
public sealed class N8nCallbackConflictException : Exception;
public interface IN8nCallbackRepository
{
    Task<ExternalExecution?> FindAsync(Guid correlation, CancellationToken token);
    Task<N8nCallbackReceipt?> ReceiptAsync(Guid execution, string eventId, CancellationToken token);
    void Add(N8nCallbackReceipt receipt);
    Task<IReadOnlyCollection<Guid>> ExpiredAsync(DateTimeOffset now, CancellationToken token);
}

public sealed class N8nCallbackApplicationService(IAgentRunRepository runs,
    IExternalExecutionRepository executions, IN8nCallbackRepository callbacks,
    IOrchestratorUnitOfWork unitOfWork, IRunTransport transport, TimeProvider clock)
{
    public async Task<N8nCallbackBinding> FindBindingAsync(Guid correlation, CancellationToken token)
    {
        var execution = await callbacks.FindAsync(correlation, token) ?? throw new KeyNotFoundException();
        if (execution.RuntimeType != "N8n" || execution.RuntimeConnectionId is not { } connection
            || execution.CallbackContract != "aicontrolcenter.n8n-async.v2"
            || string.IsNullOrWhiteSpace(execution.CallbackKeyReference) || execution.CallbackKeyVersion is not > 0)
            throw new KeyNotFoundException();
        return new(execution.Id, execution.OwnerUserId, connection, execution.CallbackContract,
            execution.CallbackKeyReference, execution.CallbackKeyVersion.Value);
    }

    public async Task<bool> ApplyAsync(N8nCallbackEvent message, string hash, CancellationToken token)
    {
        var binding = await callbacks.FindAsync(message.CallbackCorrelationId, token)
            ?? throw new KeyNotFoundException();
        if (binding.Id != message.ExecutionId || binding.RuntimeConnectionId != message.ConnectionId
            || binding.CallbackContract != message.ContractVersion || binding.RuntimeType != "N8n")
            throw new KeyNotFoundException();
        return await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            // Same Run lock and outbox transaction as normal progress. Receipt and all three
            // lifecycle changes commit together; ack is sent only after this returns.
            var run = await runs.GetForUpdateAsync(binding.AgentRunId, ct) ?? throw new KeyNotFoundException();
            var execution = await executions.GetAsync(binding.Id, true, ct) ?? throw new KeyNotFoundException();
            if (execution.OwnerUserId != run.OwnerUserId) throw new KeyNotFoundException();
            var receipt = await callbacks.ReceiptAsync(execution.Id, message.EventId, ct);
            if (receipt is not null)
            {
                if (receipt.ContentHash != hash) throw new N8nCallbackConflictException();
                return false;
            }
            if (execution.ExternalExecutionId is not null && execution.ExternalExecutionId != message.UpstreamExecutionId)
                throw new N8nCallbackConflictException();
            var now = clock.GetUtcNow();
            var applied = run.Status == AgentRunStatus.Running && !execution.IsTerminal;
            if (applied && execution.DeadlineAt <= now)
            {
                await ExpireAsync(run, execution, now, ct);
                applied = false;
            }
            if (applied)
            {
                execution.MarkSubmitted(message.UpstreamExecutionId, now);
                var succeeded = message.Status == "succeeded";
                execution.ApplyStatus(succeeded ? ExternalExecutionStatus.Succeeded : ExternalExecutionStatus.Failed,
                    succeeded ? message.Output : null, succeeded ? null : "n8n_async_failed",
                    succeeded ? null : "n8n asynchronous execution failed.", now,
                    execution.CallbackSequence + 1, hash);
                var step = run.Steps.Single(x => x.Id == execution.RunStepId);
                run.ReportStep(run.ExecutionMessageId!.Value, step.Sequence, step.Name,
                    succeeded ? RunStepStatus.Succeeded : RunStepStatus.Failed,
                    succeeded ? "Asynchronous n8n result received." : "n8n asynchronous execution failed.", now);
                run.Complete(run.ExecutionMessageId.Value, succeeded ? AgentRunStatus.Succeeded : AgentRunStatus.Failed,
                    succeeded ? message.Output : null, succeeded ? null : "n8n asynchronous execution failed.", now);
                await transport.PublishStatusAsync(run, step, now, ct);
            }
            callbacks.Add(N8nCallbackReceipt.Create(execution.Id, message.EventId, hash, applied, now));
            await unitOfWork.SaveChangesAsync(ct);
            return applied;
        }, token);
    }

    public async Task ExpirePendingAsync(CancellationToken token)
    {
        foreach (var id in await callbacks.ExpiredAsync(clock.GetUtcNow(), token))
        {
            await unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                var candidate = await executions.GetAsync(id, false, ct);
                if (candidate is null) return false;
                var run = await runs.GetForUpdateAsync(candidate.AgentRunId, ct);
                var execution = await executions.GetAsync(id, true, ct);
                if (run?.Status != AgentRunStatus.Running || execution is null || execution.IsTerminal) return false;
                await ExpireAsync(run, execution, clock.GetUtcNow(), ct);
                await unitOfWork.SaveChangesAsync(ct);
                return true;
            }, token);
        }
    }

    private async Task ExpireAsync(AgentRun run, ExternalExecution execution, DateTimeOffset now, CancellationToken token)
    {
        execution.MarkAmbiguous("n8n_callback_deadline_outcome_unknown",
            "Callback deadline elapsed; outcome unknown. Retry, fallback and Resume are blocked.", now);
        run.Complete(run.ExecutionMessageId!.Value, AgentRunStatus.Failed, null,
            "Callback deadline elapsed; outcome unknown. Retry, fallback and Resume are blocked.", now);
        await transport.PublishStatusAsync(run, run.Steps.Single(x => x.Id == execution.RunStepId), now, token);
    }
}
