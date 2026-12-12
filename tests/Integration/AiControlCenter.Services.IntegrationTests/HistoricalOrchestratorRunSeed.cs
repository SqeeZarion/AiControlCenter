using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiControlCenter.Services.IntegrationTests;

// Explicit historical column list: never use the current EF mapping to populate an older schema.
internal static class HistoricalOrchestratorRunSeed
{
    public static async Task InsertAsync(OrchestratorDbContext db, AgentRun run)
    {
        Assert.Null(run.SystemInstructionMode);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO orchestrator.agent_runs
                (id, agent_id, owner_user_id, correlation_id, agent_name, agent_code, agent_description,
                 agent_version, direction_id, direction_name, direction_code, direction_version,
                 execution_type, runtime_type, runtime_connection_id, system_prompt, model_routes_json,
                 tool_policy_json, max_input_tokens, max_output_tokens, max_estimated_cost_usd,
                 max_attempts, input, expected_outcome, status, execution_message_id, revision,
                 created_at, started_at, completed_at, result, error)
            VALUES ({run.Id}, {run.AgentId}, {run.OwnerUserId}, {run.CorrelationId}, {run.AgentName},
                {run.AgentCode}, {run.AgentDescription}, {run.AgentVersion}, {run.DirectionId},
                {run.DirectionName}, {run.DirectionCode}, {run.DirectionVersion}, {run.ExecutionType},
                {run.RuntimeType}, {run.RuntimeConnectionId}, {run.SystemPrompt},
                CAST({run.ModelRoutesJson} AS jsonb), CAST({run.ToolPolicyJson} AS jsonb),
                {run.MaxInputTokens}, {run.MaxOutputTokens}, {run.MaxEstimatedCostUsd}, {run.MaxAttempts},
                {run.Input}, {run.ExpectedOutcome.ToString()}, {run.Status.ToString()},
                {run.ExecutionMessageId}, {run.Revision}, {run.CreatedAt}, {run.StartedAt},
                {run.CompletedAt}, {run.Result}, {run.Error})
            """);
        foreach (var step in run.Steps)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO orchestrator.run_steps
                    (id, agent_run_id, sequence, name, status, log, started_at, updated_at, completed_at)
                VALUES ({step.Id}, {run.Id}, {step.Sequence}, {step.Name}, {step.Status.ToString()},
                    {step.Log}, {step.StartedAt}, {step.UpdatedAt}, {step.CompletedAt})
                """);
    }
}
