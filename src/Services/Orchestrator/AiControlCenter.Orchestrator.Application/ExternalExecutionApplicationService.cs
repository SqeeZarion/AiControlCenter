using AiControlCenter.Orchestrator.Domain;

namespace AiControlCenter.Orchestrator.Application;

public sealed record RegisterExternalExecutionCommand(Guid ExecutionId, Guid RunId, Guid MessageId,
    Guid OwnerUserId, int StepSequence, string RuntimeType, Guid? RuntimeConnectionId,
    string OperationId, string CorrelationId, string IdempotencyKey, DateTimeOffset DeadlineAt,
    string? CallbackContract = null);
public sealed record ReportExternalExecutionCommand(Guid ExecutionId, Guid RunId, Guid MessageId,
    ExternalExecutionStatus Status, ExternalDispatchState DispatchState, string? ExternalExecutionId,
    string? Result, string? SafeErrorCode, string? SafeError, DateTimeOffset? NextPollAt,
    bool HasExplicitDispatchEvidence = false);
public sealed record ExternalExecutionDto(Guid Id, Guid RunId, Guid RunStepId, int StepSequence, string RuntimeType,
    Guid? RuntimeConnectionId, string OperationId, string CorrelationId, string IdempotencyKey,
    string? ExternalExecutionId, ExternalExecutionStatus Status, ExternalDispatchState DispatchState,
    string? Result, string? SafeErrorCode, string? SafeError, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, DateTimeOffset? SubmittedAt, DateTimeOffset? CompletedAt,
    DateTimeOffset? NextPollAt, int PollAttempts, int CallbackSequence, DateTimeOffset DeadlineAt,
    DateTimeOffset? CancellationRequestedAt, DateTimeOffset? CancellationConfirmedAt);
public sealed record ExternalExecutionRegistrationResult(bool Accepted, bool AlreadyApplied,
    long Revision, AgentRunStatus RunStatus, ExternalExecutionStatus ExecutionStatus,
    ExternalDispatchState DispatchState, string? ExternalExecutionId, DateTimeOffset? NextPollAt,
    DateTimeOffset DeadlineAt, string? Result, string? SafeErrorCode, string? SafeError,
    Guid? CallbackCorrelationId = null, string? CallbackContract = null,
    string? CallbackKeyReference = null, int? CallbackKeyVersion = null);

public sealed class ExternalExecutionApplicationService(IAgentRunRepository runs,
    IExternalExecutionRepository executions, IOrchestratorUnitOfWork unitOfWork, TimeProvider timeProvider,
    IAgentRuntimeCancellationClient cancellationClient, IN8nCallbackKeyResolver? callbackKeys = null)
{
    public async Task<IReadOnlyCollection<ExternalExecutionDto>> ListAsync(Guid runId,
        Guid requestUserId, bool canViewAll, CancellationToken cancellationToken)
    {
        var run = await runs.GetAsync(runId, false, cancellationToken)
            ?? throw new AgentRunNotFoundException(runId);
        if (!canViewAll && run.OwnerUserId != requestUserId)
            throw new AgentRunNotFoundException(runId);
        var items = await executions.ListByRunAsync(runId, cancellationToken);
        return items.Select(x => new ExternalExecutionDto(x.Id, x.AgentRunId, x.RunStepId, x.StepSequence,
            x.RuntimeType, x.RuntimeConnectionId, x.OperationId, x.CorrelationId, x.IdempotencyKey,
            x.ExternalExecutionId, x.Status, x.DispatchState, x.Result, x.SafeErrorCode, x.SafeError,
            x.CreatedAt, x.UpdatedAt, x.SubmittedAt, x.CompletedAt, x.NextPollAt,
            x.PollAttempts, x.CallbackSequence, x.DeadlineAt,
            x.CancellationRequestedAt, x.CancellationConfirmedAt)).ToArray();
    }

    public async Task<ExternalExecutionCancellationDto> CancelAsync(
        CancelExternalAgentRunCommand command,
        CancellationToken cancellationToken)
    {
        var run = await runs.GetAsync(command.RunId, false, cancellationToken)
            ?? throw new AgentRunNotFoundException(command.RunId);
        if (!command.CanManageAll && run.OwnerUserId != command.RequestUserId)
            throw new AgentRunNotFoundException(command.RunId);
        if (run.Status != AgentRunStatus.Running || run.RuntimeConnectionId is null
            || string.Equals(run.RuntimeType, "NativeOpenAI", StringComparison.Ordinal))
            throw new AgentRunConflictException("Run does not have a cancellable external execution.");

        var active = (await executions.ListByRunAsync(run.Id, cancellationToken))
            .LastOrDefault(x => !x.IsTerminal && !string.IsNullOrWhiteSpace(x.ExternalExecutionId))
            ?? throw new AgentRunConflictException("Active external execution was not found.");
        if (!await cancellationClient.SupportsCancellationAsync(run.OwnerUserId,
                run.RuntimeConnectionId.Value, run.RuntimeType, cancellationToken))
            throw new AgentRunConflictException("External runtime does not support cancellation.");

        var alreadyRequested = await unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            var lockedRun = await runs.GetForUpdateAsync(run.Id, token)
                ?? throw new AgentRunNotFoundException(run.Id);
            if (lockedRun.Status != AgentRunStatus.Running)
                throw new AgentRunConflictException("Only a running Run can be cancelled.");
            var tracked = await executions.GetAsync(active.Id, true, token)
                ?? throw new AgentRunConflictException("External execution was not found.");
            var applied = tracked.MarkCancellationRequested(timeProvider.GetUtcNow());
            await unitOfWork.SaveChangesAsync(token);
            return !applied;
        }, cancellationToken);

        var idempotencyKey = $"cancel:{active.Id:N}";
        var result = await cancellationClient.CancelAsync(run.OwnerUserId,
            run.RuntimeConnectionId.Value, run.RuntimeType, active.ExternalExecutionId!,
            idempotencyKey, cancellationToken);

        DateTimeOffset requestedAt = timeProvider.GetUtcNow();
        DateTimeOffset? confirmedAt = null;
        var finalStatus = result.Status;
        string? finalSafeErrorCode = result.SafeErrorCode;
        string? finalSafeError = result.SafeError;
        await unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            var lockedRun = await runs.GetForUpdateAsync(run.Id, token)
                ?? throw new AgentRunNotFoundException(run.Id);
            var tracked = await executions.GetAsync(active.Id, true, token)
                ?? throw new AgentRunConflictException("External execution was not found.");
            requestedAt = tracked.CancellationRequestedAt ?? requestedAt;
            if (result.Status == ExternalExecutionStatus.Cancelled && !tracked.IsTerminal)
            {
                var now = timeProvider.GetUtcNow();
                tracked.ConfirmCancellation(now);
                confirmedAt = tracked.CancellationConfirmedAt;
                if (lockedRun.ExecutionMessageId is Guid messageId)
                    lockedRun.Complete(messageId, AgentRunStatus.Cancelled, null,
                        "External runtime execution was cancelled.", now);
            }
            else if (result.Status == ExternalExecutionStatus.Ambiguous && !tracked.IsTerminal)
            {
                var now = timeProvider.GetUtcNow();
                tracked.MarkAmbiguous(result.SafeErrorCode ?? "runtime_cancel_outcome_unknown",
                    result.SafeError ?? "External runtime cancellation outcome is unknown.", now);
                if (lockedRun.ExecutionMessageId is Guid messageId)
                    lockedRun.Complete(messageId, AgentRunStatus.Failed, null,
                        "External runtime cancellation outcome is unknown; retry is blocked.", now);
            }
            finalStatus = tracked.Status;
            confirmedAt = tracked.CancellationConfirmedAt;
            finalSafeErrorCode = tracked.SafeErrorCode;
            finalSafeError = tracked.SafeError;
            await unitOfWork.SaveChangesAsync(token);
            return true;
        }, cancellationToken);

        return new(run.Id, active.Id, finalStatus, alreadyRequested, requestedAt, confirmedAt,
            finalSafeErrorCode, finalSafeError);
    }

    public Task<ExternalExecutionRegistrationResult> RegisterAsync(RegisterExternalExecutionCommand command,
        CancellationToken cancellationToken) => unitOfWork.ExecuteInTransactionAsync<ExternalExecutionRegistrationResult>(async token =>
    {
        var run = await runs.GetForUpdateAsync(command.RunId, token)
            ?? throw new AgentRunNotFoundException(command.RunId);
        EnsureOwnership(run, command.MessageId, command.OwnerUserId);
        var existing = await executions.GetAsync(command.ExecutionId, true, token);
        if (existing is not null)
        {
            EnsureRegistrationMatches(existing, command);
            return Registration(run, existing, true);
        }
        if (!string.Equals(run.RuntimeType, command.RuntimeType, StringComparison.Ordinal)
            || run.RuntimeConnectionId != command.RuntimeConnectionId)
            throw new AgentRunConflictException("Runtime execution does not match the immutable run snapshot.");
        var step = run.Steps.SingleOrDefault(x => x.Sequence == command.StepSequence)
            ?? throw new AgentRunConflictException("External execution step was not started.");
        var execution = ExternalExecution.Create(command.ExecutionId, command.RunId, command.OwnerUserId,
            step.Id, command.StepSequence, command.RuntimeType, command.RuntimeConnectionId, command.OperationId,
            command.CorrelationId, command.IdempotencyKey, command.DeadlineAt, timeProvider.GetUtcNow());
        if (command.CallbackContract is not null)
        {
            var key = callbackKeys is null ? throw new N8nCallbackKeyUnavailableException()
                : await callbackKeys.BindCurrentAsync(run.OwnerUserId, run.RuntimeConnectionId!.Value, token);
            execution.EnableN8nCallback(command.CallbackContract, key.Reference, key.Version);
        }
        executions.Add(execution);
        await unitOfWork.SaveChangesAsync(token);
        return Registration(run, execution, false);
    }, cancellationToken);

    public Task<RunProgressResult> ReportAsync(ReportExternalExecutionCommand command,
        CancellationToken cancellationToken) => unitOfWork.ExecuteInTransactionAsync<RunProgressResult>(async token =>
    {
        var run = await runs.GetForUpdateAsync(command.RunId, token)
            ?? throw new AgentRunNotFoundException(command.RunId);
        var execution = await executions.GetAsync(command.ExecutionId, true, token)
            ?? throw new AgentRunConflictException("External execution was not registered.");
        if (execution.AgentRunId != run.Id || run.ExecutionMessageId != command.MessageId)
            throw new AgentRunConflictException("External execution does not match the run.");
        // An early callback can finish the Run while Start is still awaiting HTTP acceptance.
        // A late Worker report is an idempotent no-op, never a terminal-state overwrite.
        if (execution.IsTerminal || run.Status != AgentRunStatus.Running)
            return new(true, true, run.Revision, run.Status);
        var now = timeProvider.GetUtcNow();
        if (command.HasExplicitDispatchEvidence && command.Status == ExternalExecutionStatus.Failed
            && command.DispatchState == ExternalDispatchState.NotStarted)
        {
            // A default enum value/error string is not proof. Never undo accepted/unknown history.
            if (!string.IsNullOrWhiteSpace(command.ExternalExecutionId)
                || !execution.TryRejectBeforeDispatch(command.SafeErrorCode, command.SafeError, now))
                return new(true, true, run.Revision, run.Status);
            await unitOfWork.SaveChangesAsync(token);
            return new(true, false, run.Revision, run.Status);
        }
        if (command.DispatchState == ExternalDispatchState.DispatchStarted)
            execution.MarkDispatchStarted(now);
        if (command.DispatchState == ExternalDispatchState.TransportAccepted
            && !string.IsNullOrWhiteSpace(command.ExternalExecutionId))
            execution.MarkSubmitted(command.ExternalExecutionId, now, command.NextPollAt);
        if (command.Status == ExternalExecutionStatus.Ambiguous)
            execution.MarkAmbiguous(command.SafeErrorCode ?? "runtime_outcome_ambiguous",
                command.SafeError ?? "External runtime outcome is unknown.", now);
        else if (command.Status == ExternalExecutionStatus.Cancelled
            && execution.CancellationRequestedAt is not null)
            execution.ConfirmCancellation(now);
        else if (command.Status is not (ExternalExecutionStatus.Requested or ExternalExecutionStatus.Dispatching
            or ExternalExecutionStatus.Submitted))
            execution.ApplyStatus(command.Status, command.Result, command.SafeErrorCode, command.SafeError, now);
        await unitOfWork.SaveChangesAsync(token);
        return new(true, false, run.Revision, run.Status);
    }, cancellationToken);

    private static void EnsureOwnership(AgentRun run, Guid messageId, Guid owner)
    {
        if (run.OwnerUserId != owner || run.ExecutionMessageId != messageId || run.Status != AgentRunStatus.Running)
            throw new AgentRunConflictException("Run ownership or lifecycle does not allow external execution.");
    }

    public Task<ExternalExecutionRegistrationResult?> ReconcileAsync(RegisterExternalExecutionCommand command,
        CancellationToken cancellationToken) => unitOfWork.ExecuteInTransactionAsync<ExternalExecutionRegistrationResult?>(async token =>
    {
        var run = await runs.GetForUpdateAsync(command.RunId, token) ?? throw new AgentRunNotFoundException(command.RunId);
        if (run.OwnerUserId != command.OwnerUserId || run.ExecutionMessageId != command.MessageId)
            throw new AgentRunConflictException("Run ownership does not allow reconciliation.");
        var existing = await executions.GetAsync(command.ExecutionId, true, token);
        if (existing is null) return null;
        // Read-only reconciliation uses the immutable persisted contract/key binding, not a fresh
        // provider/grant lookup. This path never creates a registration or permits dispatch.
        EnsureRegistrationMatches(existing, command, compareContract: false);
        return Registration(run, existing, true);
    }, cancellationToken);

    private static void EnsureRegistrationMatches(ExternalExecution execution,
        RegisterExternalExecutionCommand command, bool compareContract = true)
    {
        if (execution.AgentRunId != command.RunId
            || execution.OwnerUserId != command.OwnerUserId
            || execution.StepSequence != command.StepSequence
            || !string.Equals(execution.RuntimeType, command.RuntimeType, StringComparison.Ordinal)
            || execution.RuntimeConnectionId != command.RuntimeConnectionId
            || compareContract && execution.CallbackContract != command.CallbackContract
            || !string.Equals(execution.OperationId, command.OperationId, StringComparison.Ordinal)
            || !string.Equals(execution.CorrelationId, command.CorrelationId, StringComparison.Ordinal)
            || !string.Equals(execution.IdempotencyKey, command.IdempotencyKey, StringComparison.Ordinal))
            throw new AgentRunConflictException(
                "Existing external execution does not match the immutable registration request.");
    }

    private static ExternalExecutionRegistrationResult Registration(AgentRun run,
        ExternalExecution execution, bool alreadyApplied) => new(true, alreadyApplied,
        run.Revision, run.Status, execution.Status, execution.DispatchState,
        execution.ExternalExecutionId, execution.NextPollAt, execution.DeadlineAt,
        execution.Result, execution.SafeErrorCode, execution.SafeError, execution.CallbackCorrelationId,
        execution.CallbackContract, execution.CallbackKeyReference, execution.CallbackKeyVersion);
}
