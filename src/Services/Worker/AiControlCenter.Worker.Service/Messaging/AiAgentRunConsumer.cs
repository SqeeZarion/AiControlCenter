using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AiControlCenter.Contracts.V1;
using AiControlCenter.Grpc.Contracts.V1;
using Grpc.Core;
using MassTransit;
using Microsoft.Extensions.Options;

namespace AiControlCenter.Worker.Service.Messaging;

public sealed class AiAgentRunConsumer(RunProgress.RunProgressClient progress,
    AiProviderExecution.AiProviderExecutionClient providers,
    AgentRuntimeExecution.AgentRuntimeExecutionClient runtimes,
    IOptions<WorkerExecutionOptions> orchestratorOptions,
    IOptions<IntegrationsExecutionOptions> integrationsOptions,
    TimeProvider timeProvider) : IConsumer<ExecuteAiAgentRunV1>
{
    private static readonly JsonSerializerOptions ModelRouteSerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public async Task Consume(ConsumeContext<ExecuteAiAgentRunV1> context)
    {
        var job = context.Message;
        var begin = await progress.BeginRunAsync(new BeginRunRequest { RunId = job.RunId.ToString(), MessageId = job.MessageId.ToString() },
            OrchestratorHeaders(), OrchestratorDeadline(), context.CancellationToken);
        if (begin.Status is "Succeeded" or "Failed" or "Cancelled"
            or "PausedProviderUnavailable" or "PausedInsufficientFunds") return;
        await ReportStep(job, RunStepProgressStatus.Running, "AI provider execution started.", context.CancellationToken);
        if (!string.Equals(job.RuntimeType, "NativeOpenAI", StringComparison.Ordinal))
        {
            await ExecuteDelegatedRuntimeAsync(job, context.CancellationToken);
            return;
        }
        var routes = JsonSerializer.Deserialize<ModelRoute[]>(job.ModelRoutesJson, ModelRouteSerializerOptions)
            ?.Where(x => x.Enabled).OrderBy(x => x.Priority).ToArray() ?? [];
        var configuredPlans = routes.SelectMany(route => Enumerable.Repeat(route, Math.Clamp(route.MaxAttempts, 1, 3)))
            .Take(job.MaxAttempts).ToArray();
        var plans = ExecutionPlan.Build(configuredPlans, job.MaxAttempts, job.AttemptOffset);
        var tools = JsonSerializer.Deserialize<string[]>(job.ToolPolicyJson) ?? [];
        var checkpoint = ReadCheckpoint(job.CheckpointJson);
        var completedTools = checkpoint.Tools.ToDictionary(tool => tool.CallId, StringComparer.Ordinal);
        var attemptReferences = checkpoint.Attempts.ToList();
        ExecuteAiProviderReply? last = null;
        var attempt = job.AttemptOffset;
        var accumulatedEstimatedCost = job.AccumulatedEstimatedCostUsd;
        foreach (var route in plans)
        {
            attempt++;
            if (route.OwnerUserId != job.OwnerUserId)
            {
                await Fail(job, "Resolved provider route owner does not match the run owner.", context.CancellationToken);
                return;
            }
            if (!route.ConnectionAvailable || route.ConnectionId == Guid.Empty)
            {
                _ = await progress.PauseRunAsync(new PauseRunRequest
                {
                    RunId = job.RunId.ToString(),
                    MessageId = job.MessageId.ToString(),
                    Status = "PausedProviderUnavailable",
                    Reason = "The run owner has no active connection for a required provider route.",
                }, OrchestratorHeaders(), OrchestratorDeadline(), context.CancellationToken);
                return;
            }
            var isPaid = route.IsPaid;
            if (isPaid && !route.PricingKnown)
            {
                await Fail(job, "Paid provider execution was blocked because model pricing is unknown.", context.CancellationToken);
                return;
            }
            if (isPaid && (!route.PaidExecutionAllowed || route.SafetyCapUsd is null
                || route.SafetyCapUsd <= 0 || route.SafetyCapUsd > job.MaxEstimatedCostUsd))
            {
                await Fail(job, "Paid provider execution requires explicit permission and a bounded safety cap.", context.CancellationToken);
                return;
            }
            if (isPaid && attempt > 1 && !route.PaidFallbackAllowed)
            {
                await Fail(job, "Automatic paid fallback is disabled for this route.", context.CancellationToken);
                return;
            }
            if (isPaid && accumulatedEstimatedCost >= job.MaxEstimatedCostUsd)
            {
                await Fail(job, "The run cost cap was reached before the next paid provider attempt.", context.CancellationToken);
                return;
            }
            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            attemptTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(route.TimeoutSeconds, 1, 300)));
            var checkpointTimestamp = timeProvider.GetUtcNow();
            var checkpointToolAuditBudget = CheckpointEnvelopeBudget.CalculateToolAuditBudget(
                job.Input,
                job.ModelRoutesJson,
                JsonSerializer.Serialize(attemptReferences, ModelRouteSerializerOptions),
                checkpoint.Version + 1,
                attempt,
                checkpointTimestamp);
            if (checkpointToolAuditBudget <= 0)
            {
                await Fail(job, "AI checkpoint has no safe capacity for another provider attempt.",
                    context.CancellationToken);
                return;
            }
            try
            {
                var idempotencyKey = $"{job.RunId:N}:{attempt}:{job.MessageId:N}";
                var executionRequest = new ExecuteAiProviderRequest
                {
                    OwnerUserId = job.OwnerUserId.ToString(),
                    ConnectionId = route.ConnectionId.ToString(),
                    ModelId = route.ModelId,
                    SystemPrompt = job.SystemPrompt,
                    Input = job.Input,
                    Scenario = route.Scenario ?? string.Empty,
                    IdempotencyKey = idempotencyKey,
                    DailyCostCapUsd = route.DailyCostCapUsd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    MonthlyCostCapUsd = route.MonthlyCostCapUsd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    MaxRequestsPerDay = route.MaxRequestsPerDay ?? 0,
                    MaxRequestsPerMonth = route.MaxRequestsPerMonth ?? 0,
                    MaxInputTokens = job.MaxInputTokens,
                    MaxOutputTokens = job.MaxOutputTokens,
                    RunCostCapUsd = Math.Max(0, job.MaxEstimatedCostUsd - accumulatedEstimatedCost)
                        .ToString(CultureInfo.InvariantCulture),
                    RouteCostCapUsd = route.SafetyCapUsd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    ExpectedProvider = route.Provider,
                    MaxToolCycles = 4,
                    CheckpointToolAuditBudgetBytes = checkpointToolAuditBudget,
                    AllowedTools = { tools },
                };
                executionRequest.PriorToolResults.AddRange(completedTools.Values.Select(MapToolInvocation));
                last = await providers.ExecuteAsync(executionRequest,
                    IntegrationsHeaders(), IntegrationsDeadline(route.TimeoutSeconds), attemptTimeout.Token);
            }
            catch (RpcException exception) when (exception.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Cancelled
                && !context.CancellationToken.IsCancellationRequested)
            {
                last = new ExecuteAiProviderReply
                {
                    FailureKind = "AmbiguousTimeout",
                    ErrorCode = "provider_attempt_timeout",
                    CanFallback = false,
                    UsageSource = "Unavailable",
                    CostSource = "Unavailable",
                    FinishStatus = "Unknown",
                    Operation = "Unknown",
                    GenerationDispatched = "unknown",
                    SafeExceptionType = nameof(RpcException),
                };
            }
            last.ProviderRequestId = ProviderCheckpointMetadataContract.CanonicalizeProviderRequestId(
                last.ProviderRequestId) ?? string.Empty;
            last.ActualModel = ProviderCheckpointMetadataContract.CanonicalizeActualModel(last.ActualModel)
                ?? string.Empty;
            last.FailureKind = ProviderCheckpointMetadataContract.CanonicalizeFailureReason(last.FailureKind)
                ?? string.Empty;
            var attemptStatus = ProviderCheckpointMetadataContract.CanonicalizeAttemptStatus(
                last.Succeeded ? "Succeeded" : last.FailureKind) ?? "Unknown";
            var attemptReport = new ReportAiAttemptRequest
            {
                RunId = job.RunId.ToString(),
                MessageId = job.MessageId.ToString(),
                Sequence = attempt,
                Provider = route.Provider,
                Model = route.ModelId,
                Status = last.Succeeded ? "Succeeded" : "Failed",
                FailureKind = last.FailureKind,
                ProviderRequestId = last.ProviderRequestId,
                InputTokens = last.InputTokens,
                OutputTokens = last.OutputTokens,
                EstimatedCostUsd = last.EstimatedCostUsd,
                ActualModel = last.ActualModel ?? string.Empty,
                IdempotencyKey = $"{job.RunId:N}:{attempt}:{job.MessageId:N}",
                RoutePriority = route.Priority,
                LatencyMilliseconds = last.LatencyMilliseconds,
                UsageSource = last.UsageSource,
                CostSource = last.CostSource,
                FinishStatus = last.FinishStatus,
                FallbackReason = last.Succeeded ? string.Empty : last.FailureKind,
                PartialOutput = last.PartialOutput ?? string.Empty,
                ErrorCode = ProviderCheckpointMetadataContract.CanonicalizeErrorCode(last.ErrorCode)
                    ?? string.Empty,
                Operation = ProviderCheckpointMetadataContract.CanonicalizeOperation(last.Operation)
                    ?? string.Empty,
                GenerationDispatched = ProviderCheckpointMetadataContract.CanonicalizeGenerationDispatched(
                    last.GenerationDispatched),
                SafeExceptionType = ProviderCheckpointMetadataContract.CanonicalizeSafeExceptionType(
                    last.SafeExceptionType) ?? string.Empty,
            };
            if (last.HasCachedInputTokens)
                attemptReport.CachedInputTokens = last.CachedInputTokens;
            foreach (var tool in last.ToolInvocations)
            {
                completedTools[tool.CallId] = ReadToolInvocation(tool);
                attemptReport.ToolInvocations.Add(tool);
            }
            attemptReferences.RemoveAll(reference => reference.Sequence == attempt);
            attemptReferences.Add(new AttemptCheckpoint(attempt, last.ProviderRequestId,
                last.ActualModel ?? string.Empty, attemptStatus));
            if (!TryCreateCheckpoint(job, checkpoint.Version + 1,
                attempt, last, completedTools.Values, attemptReferences, checkpointTimestamp,
                out var checkpointJson))
            {
                await Fail(job, "AI checkpoint exceeded the bounded persistence limit.",
                    context.CancellationToken);
                return;
            }
            attemptReport.CheckpointJson = checkpointJson;
            checkpoint = checkpoint with { Version = checkpoint.Version + 1 };
            await progress.ReportAttemptAsync(attemptReport,
                OrchestratorHeaders(), OrchestratorDeadline(), context.CancellationToken);
            var attemptCost = decimal.TryParse(last.EstimatedCostUsd, NumberStyles.Number,
                CultureInfo.InvariantCulture, out var parsedCost) ? parsedCost : 0;
            accumulatedEstimatedCost += attemptCost;
            if (isPaid && (attemptCost > route.SafetyCapUsd || accumulatedEstimatedCost > job.MaxEstimatedCostUsd))
            {
                await Fail(job, "AI execution exceeded the configured paid-provider safety cap.", context.CancellationToken);
                return;
            }
            if (last.Succeeded)
            {
                if (last.InputTokens > job.MaxInputTokens || last.OutputTokens > job.MaxOutputTokens
                    || accumulatedEstimatedCost > job.MaxEstimatedCostUsd)
                { await Fail(job, "AI execution exceeded the configured run budget.", context.CancellationToken); return; }
                await ReportStep(job, RunStepProgressStatus.Succeeded, "AI provider execution completed.", context.CancellationToken);
                await Complete(job, RunCompletionStatus.Succeeded, last.Output, null, context.CancellationToken); return;
            }
            if (last.FailureKind == "AmbiguousTimeout"
                || last.GenerationDispatched == "unknown")
            {
                const string ambiguousReason =
                    "The provider request outcome is unknown. Automatic retry, fallback, and Resume are blocked.";
                await ReportStep(job, RunStepProgressStatus.Failed, ambiguousReason,
                    context.CancellationToken);
                await Fail(job, ambiguousReason, context.CancellationToken);
                return;
            }
            var fallbackAllowed = last.CanFallback
                && (route.AllowedFallbackReasons ?? []).Contains(last.FailureKind, StringComparer.Ordinal);
            if (!fallbackAllowed)
            {
                if (last.FailureKind is "Authentication" or "QuotaExceeded" or "RateLimited"
                    or "TemporarilyUnavailable" or "ModelUnavailable" or "InsufficientFunds")
                {
                    _ = await progress.PauseRunAsync(new PauseRunRequest
                    {
                        RunId = job.RunId.ToString(),
                        MessageId = job.MessageId.ToString(),
                        Status = last.FailureKind == "InsufficientFunds"
                            ? "PausedInsufficientFunds" : "PausedProviderUnavailable",
                        Reason = last.FailureKind == "Authentication"
                            ? "The provider connection requires authentication recovery."
                            : "The configured provider route is currently unavailable.",
                    }, OrchestratorHeaders(), OrchestratorDeadline(), context.CancellationToken);
                    return;
                }
                var reason = BuildTerminalFailureReason(last);
                await ReportStep(job, RunStepProgressStatus.Failed, reason, context.CancellationToken);
                await Fail(job, reason, context.CancellationToken);
                return;
            }
        }
        var paused = last?.FailureKind == "InsufficientFunds" ? "PausedInsufficientFunds" : "PausedProviderUnavailable";
        _ = await progress.PauseRunAsync(new PauseRunRequest
        {
            RunId = job.RunId.ToString(),
            MessageId = job.MessageId.ToString(),
            Status = paused,
            Reason = "No configured model route is currently available."
        },
            OrchestratorHeaders(), OrchestratorDeadline(), context.CancellationToken);
    }

    private async Task ExecuteDelegatedRuntimeAsync(ExecuteAiAgentRunV1 job, CancellationToken token)
    {
        if (job.RuntimeConnectionId is null || job.RuntimeConnectionId == Guid.Empty)
        {
            await ReportStep(job, RunStepProgressStatus.Failed,
                "Delegated runtime connection is missing.", token);
            await Fail(job, "Delegated runtime connection is missing.", token);
            return;
        }
        var operationId = $"runtime:{job.RunId:N}:1";
        var idempotencyKey = $"{job.RunId:N}:runtime:1";
        var executionId = CreateDeterministicExecutionId(job.RunId, operationId);
        var deadline = timeProvider.GetUtcNow().AddSeconds(integrationsOptions.Value.DeadlineSeconds);
        var registrationRequest = new RegisterExternalExecutionRequest
        {
            ExecutionId = executionId.ToString(),
            RunId = job.RunId.ToString(),
            MessageId = job.MessageId.ToString(),
            OwnerUserId = job.OwnerUserId.ToString(),
            StepSequence = 1,
            RuntimeType = job.RuntimeType,
            RuntimeConnectionId = job.RuntimeConnectionId.Value.ToString(),
            OperationId = operationId,
            CorrelationId = job.CorrelationId,
            IdempotencyKey = idempotencyKey,
            DeadlineAt = deadline.ToString("O"),
        };
        var registration = job.RuntimeType is "N8n" or "OpenClaw"
            ? await progress.ReconcileExternalExecutionAsync(registrationRequest, OrchestratorHeaders(), OrchestratorDeadline(), token)
            : new RunProgressReply();
        if (!registration.Accepted)
        {
            if (job.RuntimeType == "N8n")
            {
                var capabilities = await runtimes.ValidateConnectionAsync(new ValidateAgentRuntimeConnectionRequest
                {
                    OwnerUserId = job.OwnerUserId.ToString(),
                    RuntimeConnectionId = job.RuntimeConnectionId.Value.ToString(),
                    RuntimeType = job.RuntimeType,
                }, IntegrationsHeaders(), OrchestratorDeadline(), token);
                registrationRequest.CallbackContract = capabilities.CallbackContract;
            }
            registration = await progress.RegisterExternalExecutionAsync(registrationRequest,
                OrchestratorHeaders(), OrchestratorDeadline(), token);
        }
        if (registration.Status is "Succeeded" or "Failed" or "Cancelled") return;

        AgentRuntimeExecutionReply reply;
        if (registration.AlreadyApplied)
        {
            if (DateTimeOffset.TryParse(registration.ExternalDeadlineAt, out var persistedDeadline))
                deadline = persistedDeadline;
            if (job.RuntimeType == "OpenClaw" && registration.ExternalExecutionStatus is not
                ("Succeeded" or "Failed" or "Cancelled" or "TimedOut" or "Ambiguous"))
            {
                // Recover by local identity, never by repeating Start after a lost acceptance reply.
                try
                {
                    reply = await runtimes.ReadPersistedExecutionAsync(new ReadPersistedAgentRuntimeExecutionRequest
                    {
                        OwnerUserId = job.OwnerUserId.ToString(),
                        RuntimeConnectionId = job.RuntimeConnectionId.Value.ToString(),
                        RuntimeType = job.RuntimeType,
                        ExecutionId = executionId.ToString(),
                    }, IntegrationsHeaders(), OrchestratorDeadline(), token);
                    if (!string.IsNullOrEmpty(registration.ExternalExecutionId) && !string.IsNullOrEmpty(reply.ExternalExecutionId)
                        && registration.ExternalExecutionId != reply.ExternalExecutionId)
                        reply = OpenClawRecoveryUnknown("openclaw_recovery_id_conflict", registration.ExternalExecutionId);
                }
                catch (RpcException)
                { reply = OpenClawRecoveryUnknown("openclaw_recovery_unavailable", registration.ExternalExecutionId); }
            }
            else if (registration.ExternalExecutionStatus is "Submitted" or "Running"
                && !string.IsNullOrWhiteSpace(registration.ExternalExecutionId))
            {
                reply = new AgentRuntimeExecutionReply
                {
                    State = registration.ExternalExecutionStatus,
                    DispatchEvidence = registration.ExternalDispatchState,
                    ExternalExecutionId = registration.ExternalExecutionId,
                    NextPollAt = registration.ExternalNextPollAt,
                    AwaitingCallback = !string.IsNullOrEmpty(registration.CallbackCorrelationId),
                };
            }
            else if (registration.ExternalExecutionStatus is "Succeeded" or "Failed" or "Cancelled"
                or "TimedOut" or "Ambiguous")
            {
                reply = new AgentRuntimeExecutionReply
                {
                    State = registration.ExternalExecutionStatus,
                    DispatchEvidence = registration.ExternalDispatchState,
                    ExternalExecutionId = registration.ExternalExecutionId,
                    Output = registration.ExternalResult,
                    SafeErrorCode = registration.ExternalSafeErrorCode,
                    SafeError = registration.ExternalSafeError,
                };
            }
            else
            {
                const string recoveryBlocked =
                    "Existing external dispatch cannot be proven safe to repeat. Automatic redispatch is blocked.";
                await ReportStep(job, RunStepProgressStatus.Failed, recoveryBlocked, token);
                await Fail(job, recoveryBlocked, token);
                return;
            }
        }
        else
        {
            await ReportExternalAsync(job, executionId, "Dispatching", "DispatchStarted", null, null, null, null, null, token);

            try
            {
                reply = await runtimes.StartAsync(new StartAgentRuntimeRequest
                {
                    OwnerUserId = job.OwnerUserId.ToString(),
                    RuntimeConnectionId = job.RuntimeConnectionId.Value.ToString(),
                    RuntimeType = job.RuntimeType,
                    RunId = job.RunId.ToString(),
                    StepSequence = 1,
                    OperationId = operationId,
                    CorrelationId = job.CorrelationId,
                    IdempotencyKey = idempotencyKey,
                    Input = job.Input,
                    SystemPrompt = job.SystemPrompt,
                    DeadlineAt = deadline.ToString("O"),
                    SystemInstructionMode = job.SystemInstructionMode ?? "",
                    ModelRoutesJson = job.ModelRoutesJson,
                    ToolPolicyJson = job.ToolPolicyJson,
                    CallbackCorrelationId = registration.CallbackCorrelationId,
                    ExecutionId = executionId.ToString(),
                    CallbackKeyReference = registration.CallbackKeyReference,
                    CallbackKeyVersion = registration.CallbackKeyVersion,
                }, IntegrationsHeaders(), deadline.UtcDateTime, token);
            }
            catch (RpcException exception) when (exception.StatusCode is StatusCode.FailedPrecondition
                or StatusCode.InvalidArgument or StatusCode.NotFound)
            {
                await ReportExternalAsync(job, executionId, "Failed", "NotStarted", null, null,
                    "runtime_preflight_failed", "Runtime preflight rejected the execution.", null, token);
                await ReportStep(job, RunStepProgressStatus.Failed, "Runtime preflight rejected the execution.", token);
                await Fail(job, "Runtime preflight rejected the execution.", token);
                return;
            }
            catch (RpcException) when (job.RuntimeType == "OpenClaw")
            {
                // Keep the persisted Dispatching checkpoint. A later broker delivery can only READ it.
                // Do not terminalize the Run before reconciliation, and never repeat Start on redelivery.
                throw new RpcException(new Status(StatusCode.Unavailable,
                    "OpenClaw acceptance reply unavailable; redelivery must reconcile persisted execution."));
            }
            catch (RpcException)
            {
                await ReportExternalAsync(job, executionId, "Ambiguous", "OutcomeUnknown", null, null,
                    "runtime_dispatch_outcome_unknown", "Runtime dispatch outcome is unknown.", null, token);
                await ReportStep(job, RunStepProgressStatus.Failed, "Runtime dispatch outcome is unknown.", token);
                await Fail(job, "Runtime dispatch outcome is unknown. Retry and fallback are blocked.", token);
                return;
            }
        }

        var externalExecutionId = EmptyToNull(reply.ExternalExecutionId);
        if (reply.State is "Submitted" or "Running" && externalExecutionId is null)
        {
            const string missingExecutionId =
                "Runtime accepted the execution without a stable execution identifier.";
            await ReportExternalAsync(job, executionId, "Ambiguous", "OutcomeUnknown", null, null,
                "runtime_execution_id_missing", missingExecutionId, null, token);
            await ReportStep(job, RunStepProgressStatus.Failed, missingExecutionId, token);
            await Fail(job, $"{missingExecutionId} Retry and fallback are blocked.", token);
            return;
        }
        await ReportExternalAsync(job, executionId, reply.State, reply.DispatchEvidence,
            externalExecutionId, EmptyToNull(reply.Output), EmptyToNull(reply.SafeErrorCode),
            EmptyToNull(reply.SafeError), ParseTimestamp(reply.NextPollAt), token);
        // Durable callback correlation and the Orchestrator deadline sweeper own this lifecycle.
        // Acceptance is not completion; there is no polling or second webhook dispatch.
        if (reply.AwaitingCallback) return;
        var pollAttempt = 0;
        while (reply.State is "Submitted" or "Running" && timeProvider.GetUtcNow() < deadline)
        {
            var now = timeProvider.GetUtcNow();
            var delay = ComputePollingDelay(job.RunId, pollAttempt++, now,
                ParseTimestamp(reply.NextPollAt), deadline);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            try
            {
                reply = await runtimes.GetStatusAsync(new GetAgentRuntimeStatusRequest
                {
                    OwnerUserId = job.OwnerUserId.ToString(),
                    RuntimeConnectionId = job.RuntimeConnectionId.Value.ToString(),
                    RuntimeType = job.RuntimeType,
                    ExternalExecutionId = externalExecutionId!,
                    ExecutionId = executionId.ToString(),
                }, IntegrationsHeaders(), deadline.UtcDateTime, token);
            }
            catch (RpcException) when (!token.IsCancellationRequested && timeProvider.GetUtcNow() < deadline)
            {
                reply = new AgentRuntimeExecutionReply
                {
                    State = "Running",
                    DispatchEvidence = "TransportAccepted",
                    SafeErrorCode = "runtime_status_temporarily_unavailable",
                    SafeError = "External runtime status is temporarily unavailable.",
                    NextPollAt = timeProvider.GetUtcNow().AddSeconds(5).ToString("O"),
                };
            }
            await ReportExternalAsync(job, executionId, reply.State, reply.DispatchEvidence,
                externalExecutionId, EmptyToNull(reply.Output), EmptyToNull(reply.SafeErrorCode),
                EmptyToNull(reply.SafeError), ParseTimestamp(reply.NextPollAt), token);
        }
        if (reply.State is "Submitted" or "Running")
        {
            await ReportExternalAsync(job, executionId, "Ambiguous", "OutcomeUnknown",
                externalExecutionId, null, "runtime_deadline_outcome_unknown",
                "External runtime did not report a terminal outcome before the deadline.", null, token);
            reply = new AgentRuntimeExecutionReply
            {
                State = "Ambiguous",
                SafeError = "External runtime outcome is unknown after the deadline.",
            };
        }
        if (reply.State == "Succeeded")
        {
            await ReportStep(job, RunStepProgressStatus.Succeeded, "External runtime execution completed.", token);
            await Complete(job, RunCompletionStatus.Succeeded, reply.Output, null, token);
            return;
        }
        if (reply.State == "Cancelled")
        {
            const string cancelled = "External runtime execution was cancelled.";
            await ReportStep(job, RunStepProgressStatus.Failed, cancelled, token);
            await Complete(job, RunCompletionStatus.Cancelled, null, cancelled, token);
            return;
        }
        var reason = string.IsNullOrWhiteSpace(reply.SafeError)
            ? "External runtime execution failed." : reply.SafeError;
        await ReportStep(job, RunStepProgressStatus.Failed, reason, token);
        await Fail(job, reason, token);
    }

    private static AgentRuntimeExecutionReply OpenClawRecoveryUnknown(string code, string externalId) => new()
    {
        State = "Ambiguous",
        DispatchEvidence = "OutcomeUnknown",
        ExternalExecutionId = externalId,
        SafeErrorCode = code,
        SafeError = "OpenClaw execution history is unknown; Start, retry and fallback are blocked.",
    };

    private async Task ReportExternalAsync(ExecuteAiAgentRunV1 job, Guid executionId, string status,
        string dispatchState, string? externalId, string? result, string? code, string? error,
        DateTimeOffset? nextPollAt, CancellationToken token) => _ = await progress.ReportExternalExecutionAsync(
        new ReportExternalExecutionRequest
        {
            ExecutionId = executionId.ToString(),
            RunId = job.RunId.ToString(),
            MessageId = job.MessageId.ToString(),
            Status = status,
            DispatchState = dispatchState,
            ExternalExecutionId = externalId ?? string.Empty,
            Result = result ?? string.Empty,
            SafeErrorCode = code ?? string.Empty,
            SafeError = error ?? string.Empty,
            NextPollAt = nextPollAt?.ToString("O") ?? string.Empty,
        }, OrchestratorHeaders(), OrchestratorDeadline(), token);

    private static DateTimeOffset? ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static TimeSpan ComputePollingDelay(Guid runId, int attempt, DateTimeOffset now,
        DateTimeOffset? providerNextPollAt, DateTimeOffset deadline)
    {
        var boundedAttempt = Math.Clamp(attempt, 0, 3);
        var backoffMilliseconds = 500 * (1 << boundedAttempt);
        Span<byte> attemptBytes = stackalloc byte[20];
        runId.TryWriteBytes(attemptBytes);
        BitConverter.TryWriteBytes(attemptBytes[16..], attempt);
        var hash = SHA256.HashData(attemptBytes);
        var jitterMilliseconds = BitConverter.ToUInt16(hash, 0) % 501;
        var delay = TimeSpan.FromMilliseconds(backoffMilliseconds + jitterMilliseconds);
        if (providerNextPollAt is not null && providerNextPollAt.Value > now)
            delay = delay < providerNextPollAt.Value - now ? providerNextPollAt.Value - now : delay;
        var remaining = deadline - now;
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        return delay < remaining
            ? (delay > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : delay)
            : remaining;
    }

    private static Guid CreateDeterministicExecutionId(Guid runId, string operationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{runId:N}:{operationId}"));
        Span<byte> value = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(value);
        value[6] = (byte)((value[6] & 0x0F) | 0x50);
        value[8] = (byte)((value[8] & 0x3F) | 0x80);
        return new Guid(value);
    }

    private async Task ReportStep(ExecuteAiAgentRunV1 job, RunStepProgressStatus status, string log, CancellationToken token) =>
        _ = await progress.ReportStepAsync(new ReportStepRequest
        {
            RunId = job.RunId.ToString(),
            MessageId = job.MessageId.ToString(),
            Sequence = 1,
            Name = "AI execution",
            Status = status,
            Log = log
        }, OrchestratorHeaders(), OrchestratorDeadline(), token);
    private Task Fail(ExecuteAiAgentRunV1 job, string error, CancellationToken token) => Complete(job, RunCompletionStatus.Failed, null, error, token);
    private static string BuildTerminalFailureReason(ExecuteAiProviderReply reply)
    {
        var operation = ProviderCheckpointMetadataContract.CanonicalizeOperation(reply.Operation);
        var code = ProviderCheckpointMetadataContract.CanonicalizeErrorCode(reply.ErrorCode);
        var diagnostic = operation is null && code is null
            ? string.Empty
            : $" during {operation ?? "Unknown"} [{code ?? "unknown"}]";
        return $"AI provider rejected the run ({reply.FailureKind}){diagnostic}; fallback is not permitted.";
    }
    private async Task Complete(ExecuteAiAgentRunV1 job, RunCompletionStatus status, string? result, string? error, CancellationToken token) =>
        _ = await progress.CompleteRunAsync(new CompleteRunRequest
        {
            RunId = job.RunId.ToString(),
            MessageId = job.MessageId.ToString(),
            Status = status,
            Result = result ?? string.Empty,
            Error = error ?? string.Empty
        }, OrchestratorHeaders(), OrchestratorDeadline(), token);
    private Metadata OrchestratorHeaders() => new() { { "x-worker-api-key", orchestratorOptions.Value.ApiKey } };
    private Metadata IntegrationsHeaders() => new() { { "x-worker-api-key", integrationsOptions.Value.ApiKey } };
    private DateTime OrchestratorDeadline() => timeProvider.GetUtcNow().UtcDateTime.AddSeconds(orchestratorOptions.Value.DeadlineSeconds);
    private DateTime IntegrationsDeadline(int routeTimeoutSeconds) => timeProvider.GetUtcNow().UtcDateTime.AddSeconds(
        Math.Min(integrationsOptions.Value.DeadlineSeconds, Math.Clamp(routeTimeoutSeconds, 1, 300)));

    private static CheckpointState ReadCheckpoint(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(0, [], []);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var version = root.TryGetProperty("checkpointVersion", out var versionNode) ? versionNode.GetInt32() : 0;
        var tools = root.TryGetProperty("completedToolCalls", out var toolsNode)
            ? toolsNode.Deserialize<ToolCheckpoint[]>(ModelRouteSerializerOptions) ?? [] : [];
        var attempts = root.TryGetProperty("providerAttemptReferences", out var attemptsNode)
            ? attemptsNode.Deserialize<AttemptCheckpoint[]>(ModelRouteSerializerOptions) ?? [] : [];
        return new(version, tools, attempts);
    }

    private static bool TryCreateCheckpoint(ExecuteAiAgentRunV1 job, int version, int attempt,
        ExecuteAiProviderReply result, IEnumerable<ToolCheckpoint> tools,
        IReadOnlyCollection<AttemptCheckpoint> attempts, DateTimeOffset timestamp,
        out string checkpointJson)
    {
        var root = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["checkpointVersion"] = version,
            ["logicalStepId"] = "ai-execution",
            ["confirmedContext"] = job.Input,
            ["partialOutput"] = result.PartialOutput,
            ["partialOutputIsComplete"] = false,
            ["completedToolCalls"] = JsonSerializer.SerializeToNode(tools),
            ["providerAttemptReferences"] = JsonSerializer.SerializeToNode(attempts),
            ["resumeCursor"] = attempt,
            ["lastSafeTimestamp"] = timestamp.ToString("O"),
            ["routeSnapshot"] = JsonNode.Parse(job.ModelRoutesJson),
        };
        var payload = root.ToJsonString();
        root["hash"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        checkpointJson = root.ToJsonString();
        return Encoding.UTF8.GetByteCount(checkpointJson)
            <= CheckpointEnvelopeBudget.MaximumCheckpointUtf8Bytes;
    }

    private static ToolCheckpoint ReadToolInvocation(ToolInvocationMessage value) => new(
        value.CallId, value.ToolName, value.ArgumentsJson, value.Succeeded,
        string.IsNullOrEmpty(value.Output) ? null : value.Output,
        string.IsNullOrEmpty(value.Error) ? null : value.Error,
        value.Status, value.StartedAt, value.CompletedAt, value.IdempotencyKey);

    private static ToolInvocationMessage MapToolInvocation(ToolCheckpoint value) => new()
    {
        CallId = value.CallId,
        ToolName = value.ToolName,
        ArgumentsJson = value.ArgumentsJson,
        Succeeded = value.Succeeded,
        Output = value.Output ?? string.Empty,
        Error = value.Error ?? string.Empty,
        Status = value.Status,
        StartedAt = value.StartedAt,
        CompletedAt = value.CompletedAt,
        IdempotencyKey = value.IdempotencyKey,
    };

    private sealed record CheckpointState(int Version, ToolCheckpoint[] Tools, AttemptCheckpoint[] Attempts);
    private sealed record ToolCheckpoint(string CallId, string ToolName, string ArgumentsJson,
        bool Succeeded, string? Output, string? Error, string Status, string StartedAt,
        string CompletedAt, string IdempotencyKey);
    private sealed record AttemptCheckpoint(int Sequence, string ProviderRequestId, string ActualModel, string Status);
    private sealed record ModelRoute(
        Guid OwnerUserId,
        Guid ConnectionId,
        string Provider,
        string ModelId,
        int Priority,
        bool Enabled = true,
        string? Scenario = null,
        string[]? AllowedFallbackReasons = null,
        int MaxAttempts = 1,
        int TimeoutSeconds = 60,
        bool PaidExecutionAllowed = false,
        bool PaidFallbackAllowed = false,
        decimal? SafetyCapUsd = null,
        decimal? DailyCostCapUsd = null,
        decimal? MonthlyCostCapUsd = null,
        int? MaxRequestsPerDay = null,
        int? MaxRequestsPerMonth = null,
        bool ConnectionAvailable = false,
        bool IsPaid = false,
        bool PricingKnown = false);
}

internal static class ExecutionPlan
{
    public static IReadOnlyList<T> Build<T>(IReadOnlyList<T> configuredPlans, int maxAttempts, int attemptOffset)
    {
        var remainingAttempts = Math.Max(0, maxAttempts - attemptOffset);
        if (remainingAttempts == 0 || configuredPlans.Count == 0) return [];
        if (attemptOffset == 0) return configuredPlans.Take(remainingAttempts).ToArray();

        return Enumerable.Range(0, remainingAttempts)
            .Select(index => configuredPlans[index % configuredPlans.Count])
            .ToArray();
    }
}
