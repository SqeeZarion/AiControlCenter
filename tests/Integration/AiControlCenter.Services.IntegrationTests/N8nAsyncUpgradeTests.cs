using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace AiControlCenter.Services.IntegrationTests;

public sealed partial class N8nGatewayWorkerE2eTests
{
    [Fact]
    public async Task PreviousSchemaWithCompletedRealN8nV1UpgradesWithoutHistoryLossOrGrantTransfer()
    {
        await LoginAsync(BootstrapPassword);
        using (var changed = await client!.PostAsJsonAsync("/api/identity/v1/users/me/change-password",
            new { currentPassword = BootstrapPassword, newPassword = ChangedPassword }))
            AssertStatus(changed, HttpStatusCode.NoContent, "Password change");
        await LoginAsync(ChangedPassword);
        var me = await client!.GetFromJsonAsync<JsonElement>("/api/identity/v1/users/me", Json);
        var owner = me.GetProperty("id").GetGuid();
        var connection = await PostAsync<AgentRuntimeConnectionDto>("/api/integrations/v1/agent-runtimes", new
        {
            runtimeType = "N8n",
            displayName = "V1 migration fixture",
            endpoint = "http://" + N8nHost + ":5678",
            secret = signingSecret,
            configurationJson = "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}",
        }, HttpStatusCode.Created);
        using (var grant = await client!.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
            new { enabled = true, version = connection.Version }))
            AssertStatus(grant, HttpStatusCode.OK, "V1 grant");
        await PostAsync<AgentRuntimeConnectionDto>($"/api/integrations/v1/agent-runtimes/{connection.Id}/validate", new { }, HttpStatusCode.OK);
        var runId = Guid.NewGuid();
        var idempotency = "v1-upgrade:" + runId.ToString("N");
        using var channel = GrpcChannel.ForAddress(integrations!.GrpcAddress);
        var reply = await new AiControlCenter.Grpc.Contracts.V1.AgentRuntimeExecution.AgentRuntimeExecutionClient(channel)
            .StartAsync(new AiControlCenter.Grpc.Contracts.V1.StartAgentRuntimeRequest
            {
                OwnerUserId = owner.ToString(),
                RuntimeConnectionId = connection.Id.ToString(),
                RuntimeType = "N8n",
                RunId = runId.ToString(),
                StepSequence = 1,
                OperationId = "v1-upgrade",
                CorrelationId = "v1-upgrade",
                IdempotencyKey = idempotency,
                Input = "deterministic v1 migration fixture",
                DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"),
            }, new Metadata { { "x-worker-api-key", workerKey } });
        Assert.Equal("Succeeded", reply.State);
        var upstream = Assert.Single(await ExecutionsAsync());
        Assert.Equal(upstream.Id, reply.ExternalExecutionId);
        Assert.Equal($"n8n deterministic execution {upstream.Id} completed", reply.Output);

        // Stop only these owned application fixtures before changing their isolated schema.
        await worker!.Factory.DisposeAsync();
        await orchestrator!.Factory.DisposeAsync();
        await using var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
        const string previous = "20261115195434_HardenExternalExecutionRetention";
        await db.GetService<IMigrator>().MigrateAsync(previous);
        Assert.Equal(previous, (await db.Database.GetAppliedMigrationsAsync()).Last());
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var messageId = Guid.NewGuid();
        var run = AgentRun.Create(runId, Guid.NewGuid(), owner, "v1-upgrade",
            new AgentSnapshot("V1", "v1", null, 1, "Ai", Guid.NewGuid(), "Fixture", "fixture", 1,
                "deterministic", "[]", "[]", 100, 100, 1, 1, "N8n", connection.Id), "synthetic", TestRunOutcome.Succeed, now);
        run.Begin(messageId, now.AddSeconds(1));
        run.ReportStep(messageId, 1, "AI execution", RunStepStatus.Running, null, now.AddSeconds(2));
        run.ReportStep(messageId, 1, "AI execution", RunStepStatus.Succeeded, "Persisted v1 result.", now.AddSeconds(4));
        run.Complete(messageId, AgentRunStatus.Succeeded, reply.Output, null, now.AddSeconds(4));
        await HistoricalOrchestratorRunSeed.InsertAsync(db, run);
        var executionId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO orchestrator.external_executions
                (id,agent_run_id,owner_user_id,run_step_id,step_sequence,runtime_type,runtime_connection_id,
                 operation_id,correlation_id,idempotency_key,external_execution_id,status,dispatch_state,result,
                 created_at,updated_at,deadline_at,submitted_at,completed_at,poll_attempts,callback_sequence)
            VALUES ({executionId},{run.Id},{owner},{run.Steps.Single().Id},1,'N8n',{connection.Id},
                'v1-upgrade','v1-upgrade',{idempotency},{reply.ExternalExecutionId},'Succeeded','TransportAccepted',{reply.Output},
                {now},{now.AddSeconds(4)},{now.AddMinutes(5)},{now.AddSeconds(3)},{now.AddSeconds(4)},0,0)
            """);
        var before = await V1HistoryAsync(run.Id, executionId, connection.Id);
        Assert.Equal(0, await CountCallbackColumnsAsync());
        await db.Database.MigrateAsync();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.Contains("20261126150831_AddN8nAsyncCallbacks", applied);
        Assert.Equal(db.Database.GetMigrations().Last(), applied.Last());
        Assert.Null((await db.AgentRuns.AsNoTracking().SingleAsync(x => x.Id == run.Id)).SystemInstructionMode);
        Assert.True(before == await V1HistoryAsync(run.Id, executionId, connection.Id), "V1 history changed; raw rows suppressed.");
        var legacy = await db.ExternalExecutions.AsNoTracking().SingleAsync(x => x.Id == executionId);
        Assert.Null(legacy.CallbackCorrelationId); Assert.Null(legacy.CallbackContract);
        Assert.Null(legacy.CallbackKeyReference);
        Assert.Null(legacy.CallbackKeyVersion);
        Assert.Empty(await db.Set<N8nCallbackReceipt>().ToArrayAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(upstream, Assert.Single(await ExecutionsAsync()));
        var current = (await client!.GetFromJsonAsync<AgentRuntimeConnectionDto[]>("/api/integrations/v1/agent-runtimes", Json))!.Single();
        Assert.True(current.Capabilities.ControlledExecutionEnabled); // same retained V1 grant
        using var switched = await client!.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}", new
        {
            displayName = current.DisplayName,
            endpoint = current.Endpoint,
            secret = (string?)null,
            version = current.Version,
            configurationJson = "{\"contract\":\"aicontrolcenter.n8n-async.v2\",\"webhookPath\":\"webhook/aicontrolcenter-agent-async-v2\"}",
        });
        AssertStatus(switched, HttpStatusCode.OK, "V2 configuration without new grant");
        Assert.False((await switched.Content.ReadFromJsonAsync<AgentRuntimeConnectionDto>(Json))!.Capabilities.ControlledExecutionEnabled);
        Assert.True(before == await V1HistoryAsync(run.Id, executionId, connection.Id), "V1 retained history/grant/admission changed; raw rows suppressed.");
        Assert.Empty(await AsyncExecutionsAsync());
        output.WriteLine($"Populated previous schema {previous} -> AddN8nAsyncCallbacks: V1 Run={run.Id}, Step={run.Steps.Single().Id}, ExternalExecution={executionId}, real n8n={upstream.Id}; terminal result/history/admission/grant unchanged; callback binding null; V2 not approved; n8n all-status 1 -> 1.");
    }

    private async Task<int> CountCallbackColumnsAsync()
    {
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString()); await connection.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT count(*)::int FROM information_schema.columns WHERE table_schema='orchestrator' AND table_name='external_executions' AND column_name LIKE 'callback_%' AND column_name <> 'callback_sequence'", connection);
        return (int)(await query.ExecuteScalarAsync())!;
    }
    private async Task<string> V1HistoryAsync(Guid run, Guid execution, Guid runtimeConnection)
    {
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString()); await connection.OpenAsync();
        await using var query = new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'run',to_jsonb(r)-'system_instruction_mode', 'steps',(SELECT jsonb_agg(to_jsonb(s) ORDER BY sequence) FROM orchestrator.run_steps s WHERE s.agent_run_id=r.id),
                'execution',to_jsonb(e)-ARRAY['callback_contract','callback_correlation_id','callback_key_reference','callback_key_version'],
                'admission',(SELECT to_jsonb(a) FROM integrations.n8n_dispatch_admissions a WHERE runtime_connection_id=@connection),
                'grant',(SELECT to_jsonb(g) FROM integrations.n8n_execution_grants g WHERE runtime_connection_id=@connection))::text
            FROM orchestrator.agent_runs r JOIN orchestrator.external_executions e ON e.agent_run_id=r.id
            WHERE r.id=@run AND e.id=@execution
            """, connection);
        query.Parameters.AddWithValue("run", run); query.Parameters.AddWithValue("execution", execution); query.Parameters.AddWithValue("connection", runtimeConnection);
        return (string)(await query.ExecuteScalarAsync())!;
    }
}
