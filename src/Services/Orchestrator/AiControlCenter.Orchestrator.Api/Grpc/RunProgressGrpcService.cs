using System.Security.Cryptography;
using System.Text;
using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using Grpc.Core;
using Microsoft.Extensions.Options;

namespace AiControlCenter.Orchestrator.Api.Grpc;

public sealed class RunProgressGrpcService(
    AgentRunApplicationService runs,
    ExternalExecutionApplicationService externalExecutions,
    IOptions<WorkerGrpcOptions> options, IConfiguration configuration) : RunProgress.RunProgressBase
{
    private const string ApiKeyHeader = "x-worker-api-key";

    public override async Task<RunProgressReply> BeginRun(BeginRunRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        return Map(await ExecuteAsync(
            () => runs.BeginAsync(new BeginAgentRunCommand(ids.RunId, ids.MessageId), context.CancellationToken)));
    }

    public override async Task<RunProgressReply> ReportStep(ReportStepRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        var status = request.Status switch
        {
            RunStepProgressStatus.Running => RunStepStatus.Running,
            RunStepProgressStatus.Succeeded => RunStepStatus.Succeeded,
            RunStepProgressStatus.Failed => RunStepStatus.Failed,
            _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid step status is required.")),
        };
        return Map(await ExecuteAsync(() => runs.ReportStepAsync(new ReportRunStepCommand(
            ids.RunId, ids.MessageId, request.Sequence, request.Name, status,
            string.IsNullOrWhiteSpace(request.Log) ? null : request.Log), context.CancellationToken)));
    }

    public override async Task<RunProgressReply> CompleteRun(CompleteRunRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        var status = request.Status switch
        {
            RunCompletionStatus.Succeeded => AgentRunStatus.Succeeded,
            RunCompletionStatus.Failed => AgentRunStatus.Failed,
            RunCompletionStatus.Cancelled => AgentRunStatus.Cancelled,
            _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid completion status is required.")),
        };
        return Map(await ExecuteAsync(() => runs.CompleteAsync(new CompleteAgentRunCommand(
            ids.RunId, ids.MessageId, status,
            string.IsNullOrWhiteSpace(request.Result) ? null : request.Result,
            string.IsNullOrWhiteSpace(request.Error) ? null : request.Error), context.CancellationToken)));
    }

    public override async Task<RunProgressReply> ReportAttempt(ReportAiAttemptRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        var providerRequestId = ProviderCheckpointMetadataContract.CanonicalizeProviderRequestId(
            request.ProviderRequestId);
        var actualModel = ProviderCheckpointMetadataContract.CanonicalizeActualModel(request.ActualModel);
        var provider = ProviderCheckpointMetadataContract.CanonicalizeProviderName(request.Provider) ?? string.Empty;
        var model = ProviderCheckpointMetadataContract.CanonicalizeActualModel(request.Model) ?? string.Empty;
        var status = ProviderCheckpointMetadataContract.CanonicalizeAttemptRecordStatus(request.Status) ?? string.Empty;
        var failureKind = ProviderCheckpointMetadataContract.CanonicalizeFailureReason(request.FailureKind);
        var idempotencyKey = ProviderCheckpointMetadataContract.CanonicalizeIdempotencyKey(request.IdempotencyKey)
            ?? string.Empty;
        var usageSource = ProviderCheckpointMetadataContract.CanonicalizeMetricSource(request.UsageSource)
            ?? string.Empty;
        var costSource = ProviderCheckpointMetadataContract.CanonicalizeMetricSource(request.CostSource)
            ?? string.Empty;
        var finishStatus = ProviderCheckpointMetadataContract.CanonicalizeFinishStatus(request.FinishStatus)
            ?? string.Empty;
        var fallbackReason = ProviderCheckpointMetadataContract.CanonicalizeFailureReason(request.FallbackReason);
        var errorCode = ProviderCheckpointMetadataContract.CanonicalizeErrorCode(request.ErrorCode);
        var operation = ProviderCheckpointMetadataContract.CanonicalizeOperation(request.Operation);
        var generationDispatched = ProviderCheckpointMetadataContract.CanonicalizeGenerationDispatched(
            request.GenerationDispatched);
        var safeExceptionType = ProviderCheckpointMetadataContract.CanonicalizeSafeExceptionType(
            request.SafeExceptionType);
        decimal? cost = decimal.TryParse(request.EstimatedCostUsd, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        return Map(await ExecuteAsync(() => runs.ReportAttemptAsync(new ReportAiAttemptCommand(ids.RunId,
            ids.MessageId, request.Sequence, provider, model, status,
            failureKind,
            providerRequestId,
            request.InputTokens, request.OutputTokens, cost,
            actualModel,
            idempotencyKey, request.RoutePriority, request.LatencyMilliseconds,
            request.HasCachedInputTokens ? request.CachedInputTokens : null,
            usageSource, costSource,
            finishStatus,
            fallbackReason,
            string.IsNullOrWhiteSpace(request.PartialOutput) ? null : request.PartialOutput,
            string.IsNullOrWhiteSpace(request.CheckpointJson) ? null : request.CheckpointJson,
            errorCode, operation, generationDispatched, safeExceptionType),
            context.CancellationToken)));
    }

    public override async Task<RunProgressReply> PauseRun(PauseRunRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        if (!Enum.TryParse<AgentRunStatus>(request.Status, out var status))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid paused status is required."));
        return Map(await ExecuteAsync(() => runs.PauseAsync(new PauseAgentRunCommand(ids.RunId,
            ids.MessageId, status, request.Reason), context.CancellationToken)));
    }

    public override async Task<RunProgressReply> RegisterExternalExecution(
        RegisterExternalExecutionRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        if (!Guid.TryParse(request.ExecutionId, out var executionId) || executionId == Guid.Empty
            || !Guid.TryParse(request.OwnerUserId, out var ownerId) || ownerId == Guid.Empty
            || !DateTimeOffset.TryParse(request.DeadlineAt, out var deadline))
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "Valid execution, owner and deadline values are required."));
        var connectionId = Guid.TryParse(request.RuntimeConnectionId, out var connection)
            ? connection : (Guid?)null;
        if (!string.IsNullOrEmpty(request.CallbackContract)
            && (!configuration.GetValue<bool>("AgentRuntimes:N8nAsync:Enabled")
                || request.CallbackContract != N8nCallbackEndpoints.Contract))
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Asynchronous callbacks are disabled."));
        var result = await ExecuteAsync(() => externalExecutions.RegisterAsync(new(
            executionId, ids.RunId, ids.MessageId, ownerId, request.StepSequence,
            request.RuntimeType, connectionId, request.OperationId, request.CorrelationId,
            request.IdempotencyKey, deadline, EmptyToNull(request.CallbackContract)), context.CancellationToken));
        return new RunProgressReply
        {
            Accepted = result.Accepted,
            AlreadyApplied = result.AlreadyApplied,
            Revision = result.Revision,
            Status = result.RunStatus.ToString(),
            ExternalExecutionStatus = result.ExecutionStatus.ToString(),
            ExternalDispatchState = result.DispatchState.ToString(),
            ExternalExecutionId = result.ExternalExecutionId ?? string.Empty,
            ExternalNextPollAt = result.NextPollAt?.ToString("O") ?? string.Empty,
            ExternalDeadlineAt = result.DeadlineAt.ToString("O"),
            ExternalResult = result.Result ?? string.Empty,
            ExternalSafeErrorCode = result.SafeErrorCode ?? string.Empty,
            ExternalSafeError = result.SafeError ?? string.Empty,
            CallbackCorrelationId = result.CallbackCorrelationId?.ToString() ?? string.Empty,
            CallbackContract = result.CallbackContract ?? string.Empty,
            CallbackKeyReference = result.CallbackKeyReference ?? string.Empty,
            CallbackKeyVersion = result.CallbackKeyVersion ?? 0,
        };
    }

    public override async Task<RunProgressReply> ReconcileExternalExecution(
        RegisterExternalExecutionRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        if (!Guid.TryParse(request.ExecutionId, out var execution) || execution == Guid.Empty
            || !Guid.TryParse(request.OwnerUserId, out var owner) || owner == Guid.Empty
            || !Guid.TryParse(request.RuntimeConnectionId, out var connection)
            || !DateTimeOffset.TryParse(request.DeadlineAt, out var deadline))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid reconciliation binding is required."));
        var result = await ExecuteAsync(() => externalExecutions.ReconcileAsync(new(execution,
            ids.RunId, ids.MessageId, owner, request.StepSequence, request.RuntimeType, connection,
            request.OperationId, request.CorrelationId, request.IdempotencyKey, deadline), context.CancellationToken));
        if (result is null) return new RunProgressReply { Accepted = false };
        return new RunProgressReply
        {
            Accepted = true,
            AlreadyApplied = true,
            Revision = result.Revision,
            Status = result.RunStatus.ToString(),
            ExternalExecutionStatus = result.ExecutionStatus.ToString(),
            ExternalDispatchState = result.DispatchState.ToString(),
            ExternalExecutionId = result.ExternalExecutionId ?? "",
            ExternalNextPollAt = result.NextPollAt?.ToString("O") ?? "",
            ExternalDeadlineAt = result.DeadlineAt.ToString("O"),
            ExternalResult = result.Result ?? "",
            ExternalSafeErrorCode = result.SafeErrorCode ?? "",
            ExternalSafeError = result.SafeError ?? "",
            CallbackCorrelationId = result.CallbackCorrelationId?.ToString() ?? "",
            CallbackContract = result.CallbackContract ?? "",
            CallbackKeyReference = result.CallbackKeyReference ?? "",
            CallbackKeyVersion = result.CallbackKeyVersion ?? 0,
        };
    }

    public override async Task<RunProgressReply> ReportExternalExecution(
        ReportExternalExecutionRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var ids = ParseIds(request.RunId, request.MessageId);
        if (!Guid.TryParse(request.ExecutionId, out var executionId) || executionId == Guid.Empty
            || !Enum.TryParse<ExternalExecutionStatus>(request.Status, false, out var status)
            || !Enum.TryParse<ExternalDispatchState>(request.DispatchState, false, out var dispatch)
            || !Enum.IsDefined(dispatch) || request.DispatchState != dispatch.ToString())
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "Valid external execution status is required."));
        var nextPollAt = DateTimeOffset.TryParse(request.NextPollAt, out var parsedPoll)
            ? parsedPoll : (DateTimeOffset?)null;
        return Map(await ExecuteAsync(() => externalExecutions.ReportAsync(new(
            executionId, ids.RunId, ids.MessageId, status, dispatch,
            EmptyToNull(request.ExternalExecutionId), EmptyToNull(request.Result),
            EmptyToNull(request.SafeErrorCode), EmptyToNull(request.SafeError), nextPollAt,
            HasExplicitDispatchEvidence: true),
            context.CancellationToken)));
    }

    private static async Task<RunProgressResult> ExecuteAsync(Func<Task<RunProgressResult>> action)
        => await ExecuteAsync<RunProgressResult>(action);

    private static async Task<T> ExecuteAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (AgentRunNotFoundException)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Run was not found."));
        }
        catch (AgentRunConflictException exception)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, exception.Message));
        }
        catch (N8nCallbackKeyUnavailableException)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Callback key binding is unavailable; no dispatch permitted."));
        }
        catch (AgentRunRuleViolationException exception)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, exception.Message));
        }
    }

    private void Authenticate(ServerCallContext context)
    {
        var supplied = context.RequestHeaders.GetValue(ApiKeyHeader) ?? string.Empty;
        var expectedBytes = Encoding.UTF8.GetBytes(options.Value.ApiKey);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        if (expectedBytes.Length != suppliedBytes.Length
            || !CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Worker authentication failed."));
    }

    private static (Guid RunId, Guid MessageId) ParseIds(string runId, string messageId)
    {
        if (!Guid.TryParse(runId, out var parsedRunId) || parsedRunId == Guid.Empty
            || !Guid.TryParse(messageId, out var parsedMessageId) || parsedMessageId == Guid.Empty)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid run and message ids are required."));
        return (parsedRunId, parsedMessageId);
    }

    private static RunProgressReply Map(RunProgressResult result) => new()
    {
        Accepted = result.Accepted,
        AlreadyApplied = result.AlreadyApplied,
        Revision = result.Revision,
        Status = result.Status.ToString(),
    };

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
