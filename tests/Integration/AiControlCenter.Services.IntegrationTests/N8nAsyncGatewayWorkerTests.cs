using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Orchestrator.Api;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AiControlCenter.Services.IntegrationTests;

public sealed partial class N8nGatewayWorkerE2eTests
{
    private readonly string callbackSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(48));
    private readonly int callbackRelayPort = FreePort();
    private readonly TaskCompletionSource callbackReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource callbackApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> callbackResponseStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? callbackRelay;
    private byte[]? callbackBytes;
    private bool holdAcceptance;

    private async Task StartCallbackRelayAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear(); // Do not bind the application-image HTTP/gRPC endpoints in the relay.
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.ListenAnyIP(callbackRelayPort));
        callbackRelay = builder.Build();
        callbackRelay.MapPost(N8nCallbackEndpoints.Path, async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            callbackBytes = body.ToArray(); // Only in-memory fixture evidence. Never printed or persisted.
            var timestamp = context.Request.Headers["X-AiCC-Timestamp"].ToString();
            var signature = context.Request.Headers["X-AiCC-Signature"].ToString();
            callbackReceived.TrySetResult();
            await releaseCallback.Task.WaitAsync(context.RequestAborted);
            using var forwarded = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(client!.BaseAddress!, "api/orchestrator" + N8nCallbackEndpoints.Path));
            request.Content = new ByteArrayContent(callbackBytes);
            request.Headers.Add("X-AiCC-Timestamp", timestamp);
            request.Headers.Add("X-AiCC-Signature", signature);
            using var reply = await forwarded.SendAsync(request, context.RequestAborted);
            context.Response.StatusCode = (int)reply.StatusCode;
            callbackResponseStatus.TrySetResult((int)reply.StatusCode);
            if (reply.IsSuccessStatusCode) callbackApplied.TrySetResult();
            else callbackApplied.TrySetException(new InvalidOperationException($"Callback HTTP status {(int)reply.StatusCode}; payload suppressed."));
        });
        await callbackRelay.StartAsync();
    }

    private sealed class AcceptanceBarrier(N8nGatewayWorkerE2eTests fixture) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var reply = await base.SendAsync(request, token);
            if (fixture.holdAcceptance && request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith("aicontrolcenter-agent-async-v2", StringComparison.Ordinal))
                await fixture.callbackApplied.Task.WaitAsync(token);
            return reply;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedAsyncCallbackCompletesOneRunAndSurvivesReplayRestartAndEarlyAcceptanceRace(bool early)
        => await RunSignedScenarioAsync(early, false);

    [Fact]
    public async Task AcceptedV2RevokeRedeliveryThenCallbackReconcilesWithoutRedispatch()
        => await RunSignedScenarioAsync(false, true);

    private async Task RunSignedScenarioAsync(bool early, bool revokeRedelivery, bool bomKey = false)
    {
        if (bomKey)
        {
            var material = Encoding.UTF8.GetBytes(callbackSecret + "\r\n");
            await File.WriteAllBytesAsync(Path.Combine(temporaryDirectory, "callback.key"),
                new byte[] { 0xEF, 0xBB, 0xBF }.Concat(material).ToArray());
        }
        holdAcceptance = early;
        await LoginAsync(BootstrapPassword);
        using (var changed = await client!.PostAsJsonAsync("/api/identity/v1/users/me/change-password",
            new { currentPassword = BootstrapPassword, newPassword = ChangedPassword }))
            AssertStatus(changed, HttpStatusCode.NoContent, "Password change");
        await LoginAsync(ChangedPassword);
        var connection = await PostAsync<AgentRuntimeConnectionDto>("/api/integrations/v1/agent-runtimes", new
        {
            runtimeType = "N8n",
            displayName = "Async JWT fixture",
            endpoint = "http://" + N8nHost + ":5678",
            secret = signingSecret,
            configurationJson = "{\"contract\":\"aicontrolcenter.n8n-async.v2\",\"webhookPath\":\"webhook/aicontrolcenter-agent-async-v2\"}",
        }, HttpStatusCode.Created);
        var me = await client!.GetFromJsonAsync<JsonElement>("/api/identity/v1/users/me", Json);
        ConfigureCallbackKeys(me.GetProperty("id").GetGuid(), connection.Id);
        Assert.False(connection.Capabilities.ControlledExecutionEnabled);
        using (var grant = await client!.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
            new { enabled = true, version = connection.Version }))
            AssertStatus(grant, HttpStatusCode.OK, "Independent async approval");
        await PostAsync<AgentRuntimeConnectionDto>($"/api/integrations/v1/agent-runtimes/{connection.Id}/validate", new { }, HttpStatusCode.OK);
        var direction = await PostAsync<JsonElement>("/api/control-plane/v1/directions",
            new { name = "Async fixture", code = "async-fixture", status = "Active", sortOrder = 1 }, HttpStatusCode.Created);
        var agent = await PostAsync<JsonElement>("/api/control-plane/v1/agents", new
        {
            directionId = direction.GetProperty("id").GetGuid(),
            name = "Async fixture",
            code = "async-fixture",
            status = "Active",
            executionType = "Ai",
            systemPrompt = "Deterministic fixture",
            modelRoutesJson = "[]",
            toolPolicyJson = "[]",
            maxInputTokens = 1000,
            maxOutputTokens = 1000,
            maxEstimatedCostUsd = 1,
            maxAttempts = 1,
            runtimeType = "N8n",
            runtimeConnectionId = connection.Id,
        }, HttpStatusCode.Created);
        var started = await PostAsync<AgentRunDto>("/api/orchestrator/v1/runs",
            new { agentId = agent.GetProperty("id").GetGuid(), input = "deterministic asynchronous echo" }, HttpStatusCode.Accepted);
        await callbackReceived.Task.WaitAsync(TimeSpan.FromSeconds(40));
        var awaiting = await RunAsync(started.Id);
        Assert.Equal(AgentRunStatus.Running, awaiting.Status);
        if (!early)
        {
            var firstDelivery = await workerEvidence.WaitAsync(1);
            var externalPending = await ExternalAsync(started.Id);
            Assert.Equal(ExternalExecutionStatus.Submitted, externalPending.Status);
            Assert.Null(externalPending.Result);
            Assert.Equal(AgentRunStatus.Running, (await RunAsync(started.Id)).Status);
            if (revokeRedelivery)
            {
                workerEvidence.HoldNext();
                var queued = await PostAsync<AgentRunDto>("/api/orchestrator/v1/runs",
                    new { agentId = agent.GetProperty("id").GetGuid(), input = "queued before revoke" }, HttpStatusCode.Accepted);
                await workerEvidence.Held.WaitAsync(TimeSpan.FromSeconds(5));
                var current = (await client!.GetFromJsonAsync<AgentRuntimeConnectionDto[]>("/api/integrations/v1/agent-runtimes", Json))!.Single(x => x.Id == connection.Id);
                using var revoked = await client!.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
                    new { enabled = false, version = current.Version });
                AssertStatus(revoked, HttpStatusCode.OK, "Revoke accepted execution grant");
                workerEvidence.Release();
                await workerEvidence.WaitAsync(2);
                Assert.Equal(AgentRunStatus.Failed, (await RunAsync(queued.Id)).Status);
                var blockedQueued = await ExternalAsync(queued.Id);
                Assert.Null(blockedQueued.ExternalExecutionId);
                Assert.Equal("n8n_execution_disabled_or_configuration_changed", blockedQueued.SafeErrorCode);
                var endpoint = await worker!.Factory.Services.GetRequiredService<IBus>().GetSendEndpoint(new Uri("queue:" + WorkerQueue));
                await endpoint.Send(firstDelivery.Job, send => send.MessageId = Guid.NewGuid());
                await workerEvidence.WaitAsync(3);
                Assert.Equal(AgentRunStatus.Running, (await RunAsync(started.Id)).Status);
                Assert.Equal(ExternalExecutionStatus.Submitted, (await ExternalAsync(started.Id)).Status);
                var afterRevoke = await PostAsync<AgentRunDto>("/api/orchestrator/v1/runs",
                    new { agentId = agent.GetProperty("id").GetGuid(), input = "new attempt after revoke" }, HttpStatusCode.Accepted);
                await workerEvidence.WaitAsync(4);
                Assert.Equal(AgentRunStatus.Failed, (await RunAsync(afterRevoke.Id)).Status);
                Assert.Null((await ExternalAsync(afterRevoke.Id)).ExternalExecutionId);
                output.WriteLine($"Accepted-v2 logical redelivery: Worker consumed original and new envelope with same job; queued={queued.Id} and new={afterRevoke.Id} blocked after committed revoke; no redispatch.");
            }
        }

        releaseCallback.TrySetResult();
        if (bomKey)
        {
            var status = await callbackResponseStatus.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var observed = await ExternalAsync(started.Id);
            var history = Assert.Single(await AsyncExecutionsAsync());
            Assert.Equal(history.Id, observed.ExternalExecutionId);
            await using var evidence = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
            var receipts = await evidence.Set<N8nCallbackReceipt>().CountAsync();
            output.WriteLine($"BOM workflow callback: HTTP={status}; Run={started.Id}; ExternalExecution={observed.Id}; upstream={history.Id}; upstream count=1; receipts={receipts}; persisted Run={(await RunAsync(started.Id)).Status}, execution={observed.Status}; no key/payload output.");
            Assert.Equal((int)HttpStatusCode.Accepted, status);
        }
        await callbackApplied.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await workerEvidence.WaitAsync(1);
        var finished = await RunAsync(started.Id);
        var external = await ExternalAsync(started.Id);
        Assert.Equal(AgentRunStatus.Succeeded, finished.Status);
        Assert.Equal(RunStepStatus.Succeeded, Assert.Single(finished.Steps).Status);
        Assert.Equal(ExternalExecutionStatus.Succeeded, external.Status);
        var upstream = await WaitAsyncHistoryAsync();
        Assert.Equal(external.ExternalExecutionId, upstream.Id);
        Assert.Equal($"n8n async deterministic execution {upstream.Id} completed", finished.Result);
        Assert.Equal(finished.Result, external.Result);
        if (bomKey)
        {
            await using var evidence = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
            Assert.Equal(1, await evidence.Set<N8nCallbackReceipt>().CountAsync());
            Assert.Equal(1, await evidence.Set<N8nCallbackReceipt>().CountAsync(x => x.Applied));
            Assert.Equal(1, external.CallbackSequence);
            Assert.Empty(consumeFaults);
            Assert.Equal(upstream, Assert.Single(await AsyncExecutionsAsync()));
            output.WriteLine($"BOM real n8n 2.47.5 GREEN: Run={started.Id}; ExternalExecution={external.Id}; upstream={upstream.Id}; Succeeded/Succeeded/Succeeded; receipt=1; all-status upstream=1; no replay or second dispatch.");
            return;
        }
        var initial = JsonSerializer.Serialize(finished, Json);
        var externalInitial = JsonSerializer.Serialize(external, Json);

        // Duplicate delivered after an actual Orchestrator host restart with the same persisted DB.
        var provisionedKeys = orchestrator!.Factory.Services.GetRequiredService<IConfiguration>()
            .GetSection("AgentRuntimes:N8nAsync:Connections:1").AsEnumerable().Where(x => x.Value is not null).ToArray();
        var restarted = orchestrator.Factory.WithWebHostBuilder(builder =>
        {
            foreach (var setting in provisionedKeys) builder.UseSetting(setting.Key, setting.Value);
        });
        restarted.UseKestrel(new Uri(orchestrator.HttpAddress).Port);
        await orchestrator.Factory.DisposeAsync();
        hosts.Add(restarted);
        using (var startup = restarted.CreateClient()) { }
        orchestrator = orchestrator with { Factory = restarted };
        Assert.Equal(HttpStatusCode.OK, await CallbackAsync(callbackBytes!));
        Assert.Equal(initial, JsonSerializer.Serialize(await RunAsync(started.Id), Json));
        Assert.Equal(externalInitial, JsonSerializer.Serialize(await ExternalAsync(started.Id), Json));

        var altered = JsonSerializer.Deserialize<N8nCallbackEvent>(callbackBytes!, Json)!;
        Assert.Equal(HttpStatusCode.Conflict, await CallbackAsync(JsonSerializer.SerializeToUtf8Bytes(altered with { Output = "changed" }, Json)));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallbackAsync(callbackBytes!, invalidSignature: true));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallbackAsync(
            Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(callbackBytes!)), signedBytes: callbackBytes));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallbackAsync(callbackBytes!, timestamp: DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeSeconds()));
        Assert.Equal(HttpStatusCode.NotFound, await CallbackAsync(JsonSerializer.SerializeToUtf8Bytes(altered with { CallbackCorrelationId = Guid.NewGuid() }, Json)));
        Assert.Equal(HttpStatusCode.NotFound, await CallbackAsync(JsonSerializer.SerializeToUtf8Bytes(altered with { ConnectionId = Guid.NewGuid() }, Json)));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await CallbackAsync(new byte[N8nCallbackEndpoints.MaximumBytes + 1]));
        Assert.Equal(HttpStatusCode.OK, await CallbackAsync(JsonSerializer.SerializeToUtf8Bytes(altered with { EventId = "late-event", Output = "late result" }, Json)));
        Assert.Equal(initial, JsonSerializer.Serialize(await RunAsync(started.Id), Json));
        Assert.Equal(externalInitial, JsonSerializer.Serialize(await ExternalAsync(started.Id), Json));
        Assert.Equal(upstream, Assert.Single(await AsyncExecutionsAsync()));
        await using var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
        Assert.Equal(1, await db.Set<N8nCallbackReceipt>().CountAsync(x => x.Applied));
        Assert.Equal(2, await db.Set<N8nCallbackReceipt>().CountAsync());
        Assert.Empty(consumeFaults);
        await TerminalCallbackCasesAsync(connection.Id);
        output.WriteLine($"Async real n8n 2.47.5 / early={early}, revokeRedelivery={revokeRedelivery}: Run={started.Id}; ExternalExecution={external.Id}; upstream={upstream.Id}; Running/{(early ? "Dispatching" : "Submitted")} -> Succeeded/Succeeded/Succeeded; all-status n8n 1 -> 1; one applied receipt after host restart; signed negative callbacks unchanged.");
    }

    private void ConfigureCallbackKeys(Guid owner, Guid connection)
    {
        var config = orchestrator!.Factory.Services.GetRequiredService<IConfiguration>();
        const string prefix = "AgentRuntimes:N8nAsync:Connections:1";
        config[prefix + ":OwnerUserId"] = owner.ToString(); config[prefix + ":ConnectionId"] = connection.ToString();
        config[prefix + ":KeyReference"] = "e2e-callback-key"; config[prefix + ":CurrentVersion"] = "1";
        config[prefix + ":Keys:0:Version"] = "1"; config[prefix + ":Keys:0:SecretPath"] = Path.Combine(temporaryDirectory, "callback.key");
    }

    private async Task TerminalCallbackCasesAsync(Guid connectionId)
    {
        foreach (var expired in new[] { true, false })
        {
            var now = DateTimeOffset.UtcNow;
            var created = now.AddMinutes(-3);
            var me = await client!.GetFromJsonAsync<JsonElement>("/api/identity/v1/users/me", Json);
            var owner = me.GetProperty("id").GetGuid();
            var messageId = Guid.NewGuid();
            var run = AgentRun.Create(Guid.NewGuid(), Guid.NewGuid(), owner, "callback-terminal-fixture",
                new AgentSnapshot("Fixture", "fixture", null, 1, "Ai", Guid.NewGuid(), "Fixture", "fixture", 1,
                    "deterministic", "[]", "[]", 100, 100, 1, 1, "N8n", connectionId),
                "synthetic", TestRunOutcome.Succeed, created);
            run.Begin(messageId, created.AddSeconds(1));
            run.ReportStep(messageId, 1, "AI execution", RunStepStatus.Running, null, created.AddSeconds(2));
            var execution = ExternalExecution.Create(Guid.NewGuid(), run.Id, owner, run.Steps.Single().Id, 1,
                "N8n", connectionId, "terminal-fixture", "terminal-fixture", Guid.NewGuid().ToString(),
                expired ? now.AddMinutes(-1) : now.AddMinutes(1), created.AddSeconds(3));
            execution.EnableN8nCallback(N8nCallbackEndpoints.Contract, "e2e-callback-key", 1);
            execution.MarkSubmitted("synthetic-upstream", created.AddSeconds(4));
            if (!expired)
            {
                execution.ApplyStatus(ExternalExecutionStatus.Failed, null, "synthetic_failure", "Synthetic failure.", now);
                run.Complete(messageId, AgentRunStatus.Failed, null, "Synthetic failure.", now);
            }
            await using (var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator")))
            {
                db.AgentRuns.Add(run); db.ExternalExecutions.Add(execution); await db.SaveChangesAsync();
            }
            if (expired)
            {
                await using var scope = orchestrator!.Factory.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<N8nCallbackApplicationService>().ExpirePendingAsync(CancellationToken.None);
            }
            await using var beforeDb = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
            var before = await beforeDb.AgentRuns.AsNoTracking().SingleAsync(x => x.Id == run.Id);
            var beforeExternal = await beforeDb.ExternalExecutions.AsNoTracking().SingleAsync(x => x.Id == execution.Id);
            Assert.Equal(AgentRunStatus.Failed, before.Status);
            Assert.Equal(expired ? ExternalExecutionStatus.Ambiguous : ExternalExecutionStatus.Failed, beforeExternal.Status);
            var revision = before.Revision;
            var updatedAt = beforeExternal.UpdatedAt;
            var late = new N8nCallbackEvent(N8nCallbackEndpoints.Contract, execution.CallbackCorrelationId!.Value,
                execution.Id, connectionId, "terminal-late", "synthetic-upstream", "succeeded", "must not apply");
            Assert.Equal(HttpStatusCode.OK, await CallbackAsync(JsonSerializer.SerializeToUtf8Bytes(late, Json)));
            await using var afterDb = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
            var after = await afterDb.AgentRuns.AsNoTracking().SingleAsync(x => x.Id == run.Id);
            var afterExternal = await afterDb.ExternalExecutions.AsNoTracking().SingleAsync(x => x.Id == execution.Id);
            Assert.Equal(revision, after.Revision);
            Assert.Null(after.Result);
            Assert.Equal(updatedAt, afterExternal.UpdatedAt);
            Assert.Equal(beforeExternal.Status, afterExternal.Status);
        }
    }

    private async Task<AgentRunDto> RunAsync(Guid id) => (await client!.GetFromJsonAsync<AgentRunDto>($"/api/orchestrator/v1/runs/{id}", Json))!;
    private async Task<ExternalExecutionDto> ExternalAsync(Guid id) => Assert.Single(
        (await client!.GetFromJsonAsync<ExternalExecutionDto[]>($"/api/orchestrator/v1/runs/{id}/external-executions", Json))!);
    private async Task<HttpStatusCode> CallbackAsync(byte[] bytes, bool invalidSignature = false, long? timestamp = null,
        byte[]? signedBytes = null)
    {
        var stamp = (timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var prefix = Encoding.ASCII.GetBytes(stamp + ".");
        var signed = prefix.Concat(signedBytes ?? bytes).ToArray();
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(callbackSecret), signed));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/orchestrator" + N8nCallbackEndpoints.Path);
        request.Content = new ByteArrayContent(bytes);
        request.Headers.Add("X-AiCC-Timestamp", stamp);
        request.Headers.Add("X-AiCC-Signature", invalidSignature ? new string('0', 64) : signature);
        using var response = await client!.SendAsync(request);
        var responseBytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(!Encoding.UTF8.GetString(responseBytes).Contains(callbackSecret, StringComparison.Ordinal), "Secret response check failed; output suppressed.");
        return response.StatusCode;
    }

    private async Task<UpstreamExecution[]> AsyncExecutionsAsync()
    {
        var result = await n8n.ExecAsync(["node", "-e", """
            const {DatabaseSync}=require('node:sqlite');const db=new DatabaseSync('/home/node/.n8n/database.sqlite',{readOnly:true});
            console.log(JSON.stringify(db.prepare('SELECT id,status FROM execution_entity WHERE workflowId=? ORDER BY id').all('AiCCN8nAsyncV2')));db.close();
            """]);
        Assert.True(result.ExitCode == 0, "n8n async history read failed; raw output suppressed.");
        using var rows = JsonDocument.Parse(result.Stdout);
        return rows.RootElement.EnumerateArray().Select(x => new UpstreamExecution(x.GetProperty("id").ToString(), x.GetProperty("status").GetString()!)).ToArray();
    }

    private async Task<UpstreamExecution> WaitAsyncHistoryAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var row = Assert.Single(await AsyncExecutionsAsync());
            if (row.Status == "success") return row;
            Assert.NotEqual("error", row.Status);
            await Task.Delay(100, deadline.Token);
        }
    }
}
