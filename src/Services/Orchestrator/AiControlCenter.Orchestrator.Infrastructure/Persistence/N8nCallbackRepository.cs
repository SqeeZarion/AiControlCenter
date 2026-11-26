using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using Microsoft.EntityFrameworkCore;

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence;

internal sealed class N8nCallbackRepository(OrchestratorDbContext db) : IN8nCallbackRepository
{
    public Task<ExternalExecution?> FindAsync(Guid correlation, CancellationToken token) => db.ExternalExecutions
        .AsNoTracking().SingleOrDefaultAsync(x => x.CallbackCorrelationId == correlation, token);
    public Task<N8nCallbackReceipt?> ReceiptAsync(Guid execution, string eventId, CancellationToken token) =>
        db.Set<N8nCallbackReceipt>().AsNoTracking().SingleOrDefaultAsync(x => x.ExecutionId == execution && x.EventId == eventId, token);
    public void Add(N8nCallbackReceipt receipt) => db.Add(receipt);
    public async Task<IReadOnlyCollection<Guid>> ExpiredAsync(DateTimeOffset now, CancellationToken token) =>
        await db.ExternalExecutions.AsNoTracking().Where(x => x.CallbackContract != null && x.CompletedAt == null
            && x.DeadlineAt <= now && db.AgentRuns.Any(run => run.Id == x.AgentRunId && run.Status == AgentRunStatus.Running))
            .OrderBy(x => x.DeadlineAt).Select(x => x.Id).Take(100).ToArrayAsync(token);
}
