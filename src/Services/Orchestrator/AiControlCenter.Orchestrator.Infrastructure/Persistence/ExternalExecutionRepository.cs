using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using Microsoft.EntityFrameworkCore;

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence;

internal sealed class ExternalExecutionRepository(OrchestratorDbContext dbContext) : IExternalExecutionRepository
{
    public void Add(ExternalExecution execution) => dbContext.ExternalExecutions.Add(execution);
    public Task<ExternalExecution?> GetAsync(Guid id, bool tracking, CancellationToken cancellationToken)
    {
        var query = dbContext.ExternalExecutions.AsQueryable();
        if (!tracking) query = query.AsNoTracking();
        return query.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyCollection<ExternalExecution>> ListByRunAsync(
        Guid runId,
        CancellationToken cancellationToken) => await dbContext.ExternalExecutions
        .AsNoTracking()
        .Where(x => x.AgentRunId == runId)
        .OrderBy(x => x.StepSequence)
        .ThenBy(x => x.CreatedAt)
        .ToListAsync(cancellationToken);
}
