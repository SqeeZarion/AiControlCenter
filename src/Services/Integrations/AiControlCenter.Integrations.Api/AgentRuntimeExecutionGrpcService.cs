using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using Grpc.Core;
using Microsoft.Extensions.Options;

namespace AiControlCenter.Integrations.Api;

public sealed class AgentRuntimeExecutionGrpcService(AgentRuntimeConnectionService connections,
    IOptions<InternalGrpcOptions> options, IOpenClawExecutionRecovery recovery) : AgentRuntimeExecution.AgentRuntimeExecutionBase
{
    public override async Task<ValidateAgentRuntimeConnectionReply> ValidateConnection(
        ValidateAgentRuntimeConnectionRequest request, ServerCallContext context)
    {
        Authenticate(context);
        var (owner, connectionId, runtime) = Parse(request.OwnerUserId, request.RuntimeConnectionId,
            request.RuntimeType);
        try
        {
            var resolved = await connections.ResolveAsync(owner, connectionId, runtime,
                context.CancellationToken);
            var capabilities = await resolved.Adapter.GetCapabilitiesAsync(resolved.Connection,
                resolved.Secret, context.CancellationToken);
            return new ValidateAgentRuntimeConnectionReply
            {
                Available = true,
                Code = "Available",
                SupportsCancel = capabilities.SupportsCancel,
                CallbackContract = capabilities.SupportsCallbacks ? capabilities.ContractVersion : "",
            };
        }
        catch (KeyNotFoundException)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Runtime connection was not found."));
        }
        catch (Exception error) when (runtime == AgentRuntimeKind.N8n
            && (error is DbException || error is InvalidOperationException { InnerException: DbException or TimeoutException }))
        {
            return new ValidateAgentRuntimeConnectionReply { Available = false, Code = "n8n_execution_store_unavailable" };
        }
        catch (N8nExecutionControlException error)
        {
            return new ValidateAgentRuntimeConnectionReply { Available = false, Code = error.Code };
        }
        catch (HermesExecutionControlException error)
        {
            return new ValidateAgentRuntimeConnectionReply { Available = false, Code = error.Code };
        }
        catch (InvalidOperationException)
        {
            return new ValidateAgentRuntimeConnectionReply
            { Available = false, Code = "RuntimeConnectionUnavailable" };
        }
    }
    public override async Task<AgentRuntimeExecutionReply> Start(StartAgentRuntimeRequest request,
        ServerCallContext context)
    {
        Authenticate(context);
        var (owner, connectionId, runtime) = Parse(request.OwnerUserId, request.RuntimeConnectionId,
            request.RuntimeType);
        if (!Guid.TryParse(request.RunId, out var runId) || runId == Guid.Empty
            || request.StepSequence <= 0 || !DateTimeOffset.TryParse(request.DeadlineAt, out var deadline))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid run, step and deadline are required."));
        var adapterEntered = false;
        try
        {
            var resolved = await connections.ResolveAsync(owner, connectionId, runtime, context.CancellationToken);
            adapterEntered = true;
            var result = await resolved.Adapter.StartAsync(resolved.Connection, resolved.Secret,
                new(owner, runId, request.StepSequence, request.OperationId, request.CorrelationId,
                    request.IdempotencyKey, request.Input,
                    string.IsNullOrWhiteSpace(request.SystemPrompt) ? null : request.SystemPrompt,
                    deadline, null, null,
                    Guid.TryParse(request.ExecutionId, out var executionId) ? executionId : null,
                    Guid.TryParse(request.CallbackCorrelationId, out var callbackId) ? callbackId : null,
                    string.IsNullOrEmpty(request.CallbackKeyReference) ? null : request.CallbackKeyReference,
                    request.CallbackKeyVersion > 0 ? request.CallbackKeyVersion : null,
                    string.IsNullOrEmpty(request.SystemInstructionMode) ? null : request.SystemInstructionMode,
                    request.ModelRoutesJson, request.ToolPolicyJson), context.CancellationToken);
            return Map(result);
        }
        catch (Exception error) when (runtime == AgentRuntimeKind.N8n && !adapterEntered
            && (error is DbException || error is InvalidOperationException { InnerException: DbException or TimeoutException }))
        {
            return new AgentRuntimeExecutionReply
            {
                State = "Failed",
                DispatchEvidence = "NotStarted",
                SafeErrorCode = "n8n_execution_store_unavailable",
                SafeError = "n8n execution storage is unavailable; no webhook was sent.",
            };
        }
        catch (N8nExecutionControlException error) when (!adapterEntered)
        {
            return new AgentRuntimeExecutionReply
            {
                State = "Failed",
                DispatchEvidence = "NotStarted",
                SafeErrorCode = error.Code,
                SafeError = "n8n controlled execution is disabled or requires configuration verification.",
            };
        }
        catch (Exception) when (runtime == AgentRuntimeKind.N8n && adapterEntered)
        {
            return new AgentRuntimeExecutionReply
            {
                State = "Ambiguous",
                DispatchEvidence = "OutcomeUnknown",
                SafeErrorCode = "n8n_dispatch_outcome_unknown",
                SafeError = "The n8n outcome is unknown; retry, fallback and Resume are blocked.",
            };
        }
        catch (InvalidOperationException exception)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, exception.Message));
        }
    }

    public override async Task<AgentRuntimeExecutionReply> GetStatus(GetAgentRuntimeStatusRequest request,
        ServerCallContext context)
    {
        Authenticate(context);
        var (owner, connectionId, runtime) = Parse(request.OwnerUserId, request.RuntimeConnectionId,
            request.RuntimeType);
        if (string.IsNullOrWhiteSpace(request.ExternalExecutionId))
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "External execution identifier is required."));
        if (runtime == AgentRuntimeKind.OpenClaw)
            return Map(await recovery.ObserveAsync(new(owner, connectionId, ParseExecutionId(request.ExecutionId), runtime),
                request.ExternalExecutionId, context.CancellationToken));
        var resolved = await connections.ResolveForObservationAsync(owner, connectionId, runtime, context.CancellationToken);
        return Map(await resolved.Adapter.GetStatusAsync(resolved.Connection, resolved.Secret,
            request.ExternalExecutionId, context.CancellationToken));
    }

    public override async Task<AgentRuntimeExecutionReply> ReadPersistedExecution(ReadPersistedAgentRuntimeExecutionRequest request,
        ServerCallContext context)
    {
        Authenticate(context);
        var (owner, connectionId, runtime) = Parse(request.OwnerUserId, request.RuntimeConnectionId, request.RuntimeType);
        return Map(await recovery.ReadAsync(new(owner, connectionId, ParseExecutionId(request.ExecutionId), runtime), context.CancellationToken));
    }

    private static Guid ParseExecutionId(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty ? id
        : throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid local execution identifier is required."));

    public override async Task<AgentRuntimeExecutionReply> Cancel(CancelAgentRuntimeRequest request,
        ServerCallContext context)
    {
        Authenticate(context);
        var (owner, connectionId, runtime) = Parse(request.OwnerUserId, request.RuntimeConnectionId,
            request.RuntimeType);
        if (string.IsNullOrWhiteSpace(request.ExternalExecutionId)
            || string.IsNullOrWhiteSpace(request.IdempotencyKey))
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "External execution and idempotency identifiers are required."));
        var resolved = await connections.ResolveAsync(owner, connectionId, runtime, context.CancellationToken);
        var capabilities = await resolved.Adapter.GetCapabilitiesAsync(resolved.Connection,
            resolved.Secret, context.CancellationToken);
        if (!capabilities.SupportsCancel)
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                "Runtime cancellation is not supported."));
        return Map(await resolved.Adapter.CancelAsync(resolved.Connection, resolved.Secret,
            request.ExternalExecutionId, request.IdempotencyKey, context.CancellationToken));
    }

    private static (Guid Owner, Guid Connection, AgentRuntimeKind Runtime) Parse(string ownerValue,
        string connectionValue, string runtimeValue)
    {
        if (!Guid.TryParse(ownerValue, out var owner) || owner == Guid.Empty
            || !Guid.TryParse(connectionValue, out var connection) || connection == Guid.Empty
            || !Enum.TryParse<AgentRuntimeKind>(runtimeValue, false, out var runtime)
            || runtime == AgentRuntimeKind.NativeOpenAI)
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "Valid owner, connection and delegated runtime are required."));
        return (owner, connection, runtime);
    }

    private static AgentRuntimeExecutionReply Map(AgentRuntimeStartResult result) => new()
    {
        State = result.State.ToString(),
        DispatchEvidence = result.DispatchEvidence.ToString(),
        ExternalExecutionId = result.ExternalExecutionId ?? string.Empty,
        Output = result.Output ?? string.Empty,
        SafeErrorCode = result.SafeErrorCode ?? string.Empty,
        SafeError = result.SafeError ?? string.Empty,
        NextPollAt = result.NextPollAt?.ToString("O") ?? string.Empty,
        AwaitingCallback = result.AwaitingCallback,
    };
    private static AgentRuntimeExecutionReply Map(AgentRuntimeStatusResult result) => new()
    {
        State = result.State.ToString(),
        DispatchEvidence = AgentRuntimeDispatchEvidence.TransportAccepted.ToString(),
        Output = result.Output ?? string.Empty,
        SafeErrorCode = result.SafeErrorCode ?? string.Empty,
        SafeError = result.SafeError ?? string.Empty,
        NextPollAt = result.NextPollAt?.ToString("O") ?? string.Empty,
    };

    private void Authenticate(ServerCallContext context)
    {
        var supplied = Encoding.UTF8.GetBytes(context.RequestHeaders.GetValue("x-worker-api-key") ?? string.Empty);
        var expected = Encoding.UTF8.GetBytes(options.Value.ApiKey);
        if (expected.Length == 0 || supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Worker authentication failed."));
    }
}
