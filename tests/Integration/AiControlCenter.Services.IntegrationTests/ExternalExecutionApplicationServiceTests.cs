using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class ExternalExecutionApplicationServiceTests
{
    [Fact]
    public async Task ConcurrentTerminalSuccessWinsOverCancellationReply()
    {
        var fixture = CreateFixture();
        var cancellation = new GatedCancellationClient();
        var service = fixture.Service(cancellation);

        var cancelTask = service.CancelAsync(new CancelExternalAgentRunCommand(
            fixture.Run.Id, fixture.Run.OwnerUserId, false, Guid.NewGuid()), CancellationToken.None);
        await cancellation.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Execution.ApplyStatus(ExternalExecutionStatus.Succeeded, "persisted result",
            null, null, DateTimeOffset.UtcNow);
        cancellation.Release.TrySetResult();

        var result = await cancelTask;

        Assert.Equal(ExternalExecutionStatus.Succeeded, result.Status);
        Assert.Null(result.CancellationConfirmedAt);
        Assert.Equal("persisted result", fixture.Execution.Result);
    }

    [Fact]
    public async Task ExistingExecutionIdCannotBeReusedForDifferentRegistration()
    {
        var fixture = CreateFixture();
        var service = fixture.Service(new GatedCancellationClient(releaseImmediately: true));

        await Assert.ThrowsAsync<AgentRunConflictException>(() => service.RegisterAsync(new(
            fixture.Execution.Id, fixture.Run.Id, fixture.MessageId, fixture.Run.OwnerUserId, 1,
            "Hermes", fixture.ConnectionId, "different-operation", fixture.Run.CorrelationId,
            fixture.Execution.IdempotencyKey, fixture.Execution.DeadlineAt), CancellationToken.None));
    }

    private static Fixture CreateFixture()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var run = AgentRun.Create(Guid.NewGuid(), Guid.NewGuid(), owner, "external-race",
            new AgentSnapshot("Agent", "agent", null, 1, "Ai", Guid.NewGuid(), "Direction",
                "direction", 1, "System", "[]", "[]", 100, 100, 1, 1,
                "Hermes", connectionId), "input", TestRunOutcome.Succeed, now);
        run.Begin(messageId, now.AddSeconds(1));
        run.ReportStep(messageId, 1, "AI execution", RunStepStatus.Running, null,
            now.AddSeconds(2));
        var execution = ExternalExecution.Create(Guid.NewGuid(), run.Id, owner,
            run.Steps.Single().Id, 1, "Hermes", connectionId, "operation",
            run.CorrelationId, "external-idempotency", now.AddMinutes(5), now.AddSeconds(3));
        execution.MarkSubmitted("external-42", now.AddSeconds(4));
        return new(run, execution, connectionId, messageId);
    }

    private sealed record Fixture(AgentRun Run, ExternalExecution Execution, Guid ConnectionId,
        Guid MessageId)
    {
        public ExternalExecutionApplicationService Service(IAgentRuntimeCancellationClient cancellation) =>
            new(new RunRepository(Run), new ExecutionRepository(Execution), new UnitOfWork(),
                TimeProvider.System, cancellation);
    }

    private sealed class RunRepository(AgentRun run) : IAgentRunRepository
    {
        public void Add(AgentRun item) => throw new NotSupportedException();
        public Task<AgentRunPage> ListAsync(ListAgentRunsQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<AgentRunOperationsData> GetOperationsAsync(Guid requestUserId, bool canViewAll,
            int recentLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AgentRun?> GetAsync(Guid id, bool tracking, CancellationToken cancellationToken) =>
            Task.FromResult(id == run.Id ? run : null);
        public Task<AgentRun?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(id == run.Id ? run : null);
    }

    private sealed class ExecutionRepository(ExternalExecution execution) : IExternalExecutionRepository
    {
        public void Add(ExternalExecution item) => throw new NotSupportedException();
        public Task<ExternalExecution?> GetAsync(Guid id, bool tracking,
            CancellationToken cancellationToken) => Task.FromResult(id == execution.Id ? execution : null);
        public Task<IReadOnlyCollection<ExternalExecution>> ListByRunAsync(Guid runId,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<ExternalExecution>>(
            execution.AgentRunId == runId ? [execution] : []);
    }

    private sealed class UnitOfWork : IOrchestratorUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken) => Task.FromResult(1);
        public Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action,
            CancellationToken cancellationToken) => action(cancellationToken);
    }

    private sealed class GatedCancellationClient(bool releaseImmediately = false)
        : IAgentRuntimeCancellationClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> SupportsCancellationAsync(Guid ownerUserId, Guid connectionId,
            string runtimeType, CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task<ExternalRuntimeCancellationResult> CancelAsync(Guid ownerUserId,
            Guid connectionId, string runtimeType, string externalExecutionId, string idempotencyKey,
            CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            if (releaseImmediately) Release.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(ExternalExecutionStatus.Cancelled, null, null);
        }
    }
}
