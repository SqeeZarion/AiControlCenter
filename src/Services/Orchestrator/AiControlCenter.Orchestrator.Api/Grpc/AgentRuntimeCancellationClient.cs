using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using Grpc.Core;

namespace AiControlCenter.Orchestrator.Api.Grpc;

public sealed class AgentRuntimeCancellationClient(
    AgentRuntimeExecution.AgentRuntimeExecutionClient client,
    IConfiguration configuration) : IAgentRuntimeCancellationClient
{
    public async Task<bool> SupportsCancellationAsync(Guid ownerUserId, Guid connectionId,
        string runtimeType, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await client.ValidateConnectionAsync(new ValidateAgentRuntimeConnectionRequest
            {
                OwnerUserId = ownerUserId.ToString(),
                RuntimeConnectionId = connectionId.ToString(),
                RuntimeType = runtimeType,
            }, Headers(), cancellationToken: cancellationToken);
            return reply.Available && reply.SupportsCancel;
        }
        catch (RpcException)
        {
            return false;
        }
    }

    public async Task<ExternalRuntimeCancellationResult> CancelAsync(Guid ownerUserId,
        Guid connectionId, string runtimeType, string externalExecutionId,
        string idempotencyKey, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await client.CancelAsync(new CancelAgentRuntimeRequest
            {
                OwnerUserId = ownerUserId.ToString(),
                RuntimeConnectionId = connectionId.ToString(),
                RuntimeType = runtimeType,
                ExternalExecutionId = externalExecutionId,
                IdempotencyKey = idempotencyKey,
            }, Headers(), cancellationToken: cancellationToken);
            return new(ParseStatus(reply.State), Empty(reply.SafeErrorCode), Empty(reply.SafeError));
        }
        catch (RpcException exception) when (exception.StatusCode is StatusCode.FailedPrecondition
            or StatusCode.InvalidArgument or StatusCode.NotFound)
        {
            return new(ExternalExecutionStatus.Failed, "runtime_cancel_rejected",
                "External runtime rejected the cancellation request.");
        }
        catch (RpcException)
        {
            return new(ExternalExecutionStatus.Ambiguous, "runtime_cancel_outcome_unknown",
                "External runtime cancellation outcome is unknown.");
        }
    }

    private Metadata Headers()
    {
        var apiKey = configuration["WorkerGrpc:ApiKey"]
            ?? throw new InvalidOperationException("WorkerGrpc:ApiKey is required.");
        return new Metadata { { "x-worker-api-key", apiKey } };
    }

    private static ExternalExecutionStatus ParseStatus(string value) => value switch
    {
        "Cancelled" => ExternalExecutionStatus.Cancelled,
        "Ambiguous" => ExternalExecutionStatus.Ambiguous,
        "Failed" => ExternalExecutionStatus.Failed,
        "Submitted" => ExternalExecutionStatus.Submitted,
        _ => ExternalExecutionStatus.Running,
    };

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
