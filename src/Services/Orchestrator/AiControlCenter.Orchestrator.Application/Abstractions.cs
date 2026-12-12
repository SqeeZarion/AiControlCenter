using AiControlCenter.Orchestrator.Domain;

namespace AiControlCenter.Orchestrator.Application;

public interface IAgentRunRepository
{
    void Add(AgentRun run);
    Task<AgentRunPage> ListAsync(ListAgentRunsQuery query, CancellationToken cancellationToken);
    Task<AgentRunOperationsData> GetOperationsAsync(
        Guid requestUserId,
        bool canViewAll,
        int recentLimit,
        CancellationToken cancellationToken);
    Task<AgentRun?> GetAsync(Guid id, bool tracking, CancellationToken cancellationToken);
    Task<AgentRun?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken);
}

public interface IExternalExecutionRepository
{
    void Add(ExternalExecution execution);
    Task<ExternalExecution?> GetAsync(Guid id, bool tracking, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<ExternalExecution>> ListByRunAsync(
        Guid runId,
        CancellationToken cancellationToken);
}

public interface IAgentRuntimeCancellationClient
{
    Task<bool> SupportsCancellationAsync(
        Guid ownerUserId,
        Guid connectionId,
        string runtimeType,
        CancellationToken cancellationToken);
    Task<ExternalRuntimeCancellationResult> CancelAsync(
        Guid ownerUserId,
        Guid connectionId,
        string runtimeType,
        string externalExecutionId,
        string idempotencyKey,
        CancellationToken cancellationToken);
}

public sealed record AgentRunPage(IReadOnlyCollection<AgentRun> Items, int TotalCount);

public sealed record AgentRunOperationsData(
    IReadOnlyDictionary<AgentRunStatus, int> Counts,
    IReadOnlyCollection<AgentRun> RecentRuns);

public interface IOrchestratorUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
    Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken);
}

public interface IAgentCatalogClient
{
    Task<AgentSnapshot> GetRunnableAgentAsync(
        Guid agentId,
        string delegatedAuthorization,
        CancellationToken cancellationToken);
}

public interface IAiProviderRouteResolver
{
    Task<string> ResolveAsync(
        Guid ownerUserId,
        string logicalRoutesJson,
        CancellationToken cancellationToken);
    Task<bool> PreflightAsync(
        Guid ownerUserId,
        string resolvedRoutesJson,
        CancellationToken cancellationToken);
    Task<AgentRunResumeSafetyDto> InspectResumeSafetyAsync(
        Guid ownerUserId,
        string provider,
        string idempotencyKey,
        CancellationToken cancellationToken);
}

public interface IRunTransport
{
    Task QueueAsync(AgentRun run, Guid messageId, CancellationToken cancellationToken);
    Task PublishStatusAsync(
        AgentRun run,
        RunStep? runStep,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken);
}
