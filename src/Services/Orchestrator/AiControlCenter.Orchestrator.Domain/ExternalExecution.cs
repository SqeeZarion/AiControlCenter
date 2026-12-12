namespace AiControlCenter.Orchestrator.Domain;

public enum ExternalExecutionStatus
{
    Requested,
    Dispatching,
    Submitted,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    TimedOut,
    Ambiguous,
}

public enum ExternalDispatchState
{
    NotStarted,
    DispatchStarted,
    TransportAccepted,
    OutcomeUnknown,
}

public sealed class ExternalExecution
{
    public const int RuntimeTypeMaxLength = 32;
    public const int OperationIdMaxLength = 128;
    public const int IdempotencyKeyMaxLength = 160;
    public const int ExternalIdMaxLength = 256;
    public const int SafeErrorMaxLength = 1000;
    public const int ResultMaxLength = 4000;

    private ExternalExecution() { }

    private ExternalExecution(Guid id, Guid runId, Guid ownerUserId, Guid runStepId, int stepSequence,
        string runtimeType, Guid? connectionId, string operationId, string correlationId,
        string idempotencyKey, DateTimeOffset deadlineAt, DateTimeOffset now)
    {
        if (id == Guid.Empty || runId == Guid.Empty || ownerUserId == Guid.Empty || runStepId == Guid.Empty)
            throw new ArgumentException("Execution, run, owner and step identifiers are required.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSequence);
        Id = id; AgentRunId = runId; OwnerUserId = ownerUserId; RunStepId = runStepId; StepSequence = stepSequence;
        RuntimeType = Require(runtimeType, RuntimeTypeMaxLength, nameof(runtimeType));
        RuntimeConnectionId = connectionId;
        OperationId = Require(operationId, OperationIdMaxLength, nameof(operationId));
        CorrelationId = Require(correlationId, AgentRun.CorrelationIdMaxLength, nameof(correlationId));
        IdempotencyKey = Require(idempotencyKey, IdempotencyKeyMaxLength, nameof(idempotencyKey));
        CreatedAt = UpdatedAt = now.ToUniversalTime();
        DeadlineAt = deadlineAt.ToUniversalTime();
        if (DeadlineAt <= CreatedAt) throw new ArgumentOutOfRangeException(nameof(deadlineAt));
        Status = ExternalExecutionStatus.Requested;
        DispatchState = ExternalDispatchState.NotStarted;
    }

    public Guid Id { get; private set; }
    public Guid AgentRunId { get; private set; }
    public Guid OwnerUserId { get; private set; }
    public Guid RunStepId { get; private set; }
    public int StepSequence { get; private set; }
    public string RuntimeType { get; private set; } = string.Empty;
    public Guid? RuntimeConnectionId { get; private set; }
    public string OperationId { get; private set; } = string.Empty;
    public string CorrelationId { get; private set; } = string.Empty;
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string? ExternalExecutionId { get; private set; }
    public ExternalExecutionStatus Status { get; private set; }
    public ExternalDispatchState DispatchState { get; private set; }
    public string? Result { get; private set; }
    public string? SafeErrorCode { get; private set; }
    public string? SafeError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset DeadlineAt { get; private set; }
    public DateTimeOffset? SubmittedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? CancellationRequestedAt { get; private set; }
    public DateTimeOffset? CancellationConfirmedAt { get; private set; }
    public DateTimeOffset? NextPollAt { get; private set; }
    public int PollAttempts { get; private set; }
    public int CallbackSequence { get; private set; }
    public string? LastCallbackHash { get; private set; }
    public Guid? CallbackCorrelationId { get; private set; }
    public string? CallbackContract { get; private set; }
    public string? CallbackKeyReference { get; private set; }
    public int? CallbackKeyVersion { get; private set; }
    public uint Version { get; private set; }

    public bool IsTerminal => Status is ExternalExecutionStatus.Succeeded or ExternalExecutionStatus.Failed
        or ExternalExecutionStatus.Cancelled or ExternalExecutionStatus.TimedOut or ExternalExecutionStatus.Ambiguous;

    public static ExternalExecution Create(Guid id, Guid runId, Guid ownerUserId, Guid runStepId, int stepSequence,
        string runtimeType, Guid? connectionId, string operationId, string correlationId,
        string idempotencyKey, DateTimeOffset deadlineAt, DateTimeOffset now) =>
        new(id, runId, ownerUserId, runStepId, stepSequence, runtimeType, connectionId, operationId,
            correlationId, idempotencyKey, deadlineAt, now);

    public void EnableN8nCallback(string contract, string keyReference, int keyVersion)
    {
        if (RuntimeType != "N8n" || RuntimeConnectionId is null
            || contract != "aicontrolcenter.n8n-async.v2" || Status != ExternalExecutionStatus.Requested
            || CallbackCorrelationId is not null)
            throw new InvalidOperationException("Invalid asynchronous execution binding.");
        CallbackContract = contract;
        CallbackKeyReference = Require(keyReference, 128, nameof(keyReference));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keyVersion);
        CallbackKeyVersion = keyVersion;
        CallbackCorrelationId = Guid.NewGuid();
    }

    public void MarkDispatchStarted(DateTimeOffset now)
    {
        EnsureMutable();
        if (Status != ExternalExecutionStatus.Requested) return;
        Status = ExternalExecutionStatus.Dispatching;
        DispatchState = ExternalDispatchState.DispatchStarted;
        Touch(now);
    }

    public void MarkSubmitted(string externalExecutionId, DateTimeOffset now, DateTimeOffset? nextPollAt = null)
    {
        EnsureMutable();
        var acceptedExternalExecutionId = Require(externalExecutionId, ExternalIdMaxLength,
            nameof(externalExecutionId));
        if (ExternalExecutionId is not null
            && !string.Equals(ExternalExecutionId, acceptedExternalExecutionId, StringComparison.Ordinal))
            throw new InvalidOperationException("An accepted external execution identifier is immutable.");
        ExternalExecutionId = acceptedExternalExecutionId;
        Status = ExternalExecutionStatus.Submitted;
        DispatchState = ExternalDispatchState.TransportAccepted;
        SubmittedAt = now.ToUniversalTime();
        NextPollAt = nextPollAt?.ToUniversalTime();
        Touch(now);
    }

    public bool TryRejectBeforeDispatch(string? errorCode, string? safeError, DateTimeOffset now)
    {
        if (IsTerminal || ExternalExecutionId is not null || SubmittedAt is not null
            || Status is not (ExternalExecutionStatus.Requested or ExternalExecutionStatus.Dispatching)
            || DispatchState is not (ExternalDispatchState.NotStarted or ExternalDispatchState.DispatchStarted))
            return false;
        errorCode = Optional(errorCode, 128, nameof(errorCode));
        safeError = Optional(safeError, SafeErrorMaxLength, nameof(safeError));
        DispatchState = ExternalDispatchState.NotStarted;
        ApplyStatus(ExternalExecutionStatus.Failed, null, errorCode, safeError, now);
        return true;
    }

    public void ApplyStatus(ExternalExecutionStatus status, string? result, string? errorCode,
        string? safeError, DateTimeOffset now, int? callbackSequence = null, string? callbackHash = null)
    {
        if (IsTerminal) return;
        if (status is ExternalExecutionStatus.Requested or ExternalExecutionStatus.Dispatching)
            throw new ArgumentOutOfRangeException(nameof(status));
        if (callbackSequence is not null)
        {
            if (callbackSequence <= CallbackSequence) return;
            CallbackSequence = callbackSequence.Value;
            LastCallbackHash = Optional(callbackHash, 128, nameof(callbackHash));
        }
        Status = status;
        Result = Optional(result, ResultMaxLength, nameof(result));
        SafeErrorCode = Optional(errorCode, 128, nameof(errorCode));
        SafeError = Optional(safeError, SafeErrorMaxLength, nameof(safeError));
        if (status == ExternalExecutionStatus.Running) PollAttempts++;
        if (status is ExternalExecutionStatus.Succeeded or ExternalExecutionStatus.Failed
            or ExternalExecutionStatus.Cancelled or ExternalExecutionStatus.TimedOut
            or ExternalExecutionStatus.Ambiguous)
            CompletedAt = now.ToUniversalTime();
        Touch(now);
    }

    public void MarkAmbiguous(string code, string safeError, DateTimeOffset now)
    {
        if (IsTerminal) return;
        DispatchState = ExternalDispatchState.OutcomeUnknown;
        ApplyStatus(ExternalExecutionStatus.Ambiguous, null, code, safeError, now);
    }

    public bool MarkCancellationRequested(DateTimeOffset now)
    {
        EnsureMutable();
        if (CancellationRequestedAt is not null) return false;
        CancellationRequestedAt = now.ToUniversalTime();
        Touch(now);
        return true;
    }

    public void ConfirmCancellation(DateTimeOffset now)
    {
        if (IsTerminal)
        {
            if (Status == ExternalExecutionStatus.Cancelled) return;
            throw new InvalidOperationException("A terminal external execution cannot be cancelled.");
        }
        CancellationRequestedAt ??= now.ToUniversalTime();
        CancellationConfirmedAt = now.ToUniversalTime();
        ApplyStatus(ExternalExecutionStatus.Cancelled, null, "runtime_execution_cancelled",
            "External runtime execution was cancelled.", now);
    }

    private void EnsureMutable()
    {
        if (IsTerminal) throw new InvalidOperationException("Terminal external execution is immutable.");
    }

    private void Touch(DateTimeOffset now) => UpdatedAt = now.ToUniversalTime();

    private static string Require(string? value, int max, string name)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) || normalized.Length > max
            ? throw new ArgumentException($"Value must contain 1-{max} characters.", name)
            : normalized;
    }

    private static string? Optional(string? value, int max, string name)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        return normalized.Length > max ? throw new ArgumentException($"Value exceeds {max} characters.", name) : normalized;
    }
}
