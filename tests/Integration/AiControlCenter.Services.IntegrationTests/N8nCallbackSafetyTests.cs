using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiControlCenter.Orchestrator.Api;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

namespace AiControlCenter.Services.IntegrationTests;

// Component tests: real callback endpoint, independent HTTP scopes/transactions and PostgreSQL.
// Full Gateway/RabbitMQ/Worker/real-n8n evidence is in N8nGatewayWorkerE2eTests.
public sealed class N8nCallbackSafetyTests(ITestOutputHelper output) : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-callback-safety-" + Guid.NewGuid().ToString("N"));
    private readonly Guid ownerA = Guid.NewGuid(), ownerB = Guid.NewGuid(), connectionA = Guid.NewGuid(), connectionB = Guid.NewGuid();
    private readonly string keyA1 = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(48));
    private readonly string keyA2 = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(48));
    private readonly string keyB = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(48));
    private readonly CallbackLockBarrier barrier = new();
    private readonly CountingTransport transport = new();
    private WebApplication app = null!;
    private HttpClient client = null!;
    private ConfigurationManager configuration = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "a1.key"), keyA1);
        await File.WriteAllTextAsync(Path.Combine(directory, "a2.key"), keyA2);
        await File.WriteAllTextAsync(Path.Combine(directory, "b1.key"), keyB);
        await postgres.StartAsync();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:OrchestratorDatabase"] = postgres.GetConnectionString(),
            ["AgentRuntimes:N8nAsync:Enabled"] = "true",
            // Deliberate legacy trap: GREEN must ignore this global key entirely.
            ["AgentRuntimes:N8nAsync:CallbackSecretPath"] = Path.Combine(directory, "a1.key"),
        });
        configuration = builder.Configuration;
        ConfigureKeys(0, ownerA, connectionA, "fixture-a", (1, "a1.key"), (2, "a2.key"));
        ConfigureKeys(1, ownerB, connectionB, "fixture-b", (1, "b1.key"));
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddOrchestratorApplication();
        builder.Services.AddOrchestratorInfrastructure(configuration);
        builder.Services.ConfigureDbContext<OrchestratorDbContext>(options => options.AddInterceptors(barrier));
        builder.Services.AddSingleton<IRunTransport>(transport);
        builder.Services.AddSingleton<IAgentRuntimeCancellationClient, NoCancellation>();
        builder.Services.AddScoped<N8nCallbackKeyRing>();
        builder.Services.AddScoped<IN8nCallbackKeyResolver>(provider => provider.GetRequiredService<N8nCallbackKeyRing>());
        app = builder.Build();
        app.MapN8nCallbacks();
        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.MigrateAsync();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };
    }

    [Fact]
    public async Task KeyARejectsExecutionBWithoutReceiptAndOnlyBoundKeyBCompletes()
    {
        var execution = await RegisterAsync(ownerB, connectionB);
        var bytes = Body(execution, "event-b", "result-b");
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(bytes, keyA1));
        await AssertPendingAsync(execution.Id);
        var sourceA = await RegisterAsync(ownerA, connectionA);
        var alias = System.Text.Json.Nodes.JsonNode.Parse(bytes)!.AsObject();
        alias["callbackCorrelationId"] = sourceA.CallbackCorrelationId!.Value.ToString();
        alias["CallbackCorrelationId"] = execution.CallbackCorrelationId!.Value.ToString();
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(Encoding.UTF8.GetBytes(alias.ToJsonString()), keyA1));
        await AssertPendingAsync(sourceA.Id); await AssertPendingAsync(execution.Id);
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(bytes, keyB));
        await AssertTerminalAsync(execution.Id, "result-b", 1);
        output.WriteLine("Key A -> execution B: 401, receipt=0, unchanged; bound key B -> 202, applied once.");
    }

    [Fact]
    public async Task RotationKeepsAcceptedOldVersionAndPinsNewExecutionToNewVersion()
    {
        var old = await RegisterAsync(ownerA, connectionA);
        configuration["AgentRuntimes:N8nAsync:Connections:0:CurrentVersion"] = "999";
        configuration["AgentRuntimes:N8nAsync:CallbackSecretPath"] = Path.Combine(directory, "a2.key");
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(Body(old, "old-event", "old-result"), keyA1));
        configuration["AgentRuntimes:N8nAsync:Connections:0:CurrentVersion"] = "2";
        var current = await RegisterAsync(ownerA, connectionA);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Body(current, "new-event", "new-result"), keyA1));
        await AssertPendingAsync(current.Id);
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(Body(current, "new-event", "new-result"), keyA2));
        await AssertTerminalAsync(old.Id, "old-result", 1);
        await AssertTerminalAsync(current.Id, "new-result", 1);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var bindings = await db.ExternalExecutions.AsNoTracking().OrderBy(x => x.CreatedAt).ToArrayAsync();
        Assert.Equal(1, ReadVersion(bindings.Single(x => x.Id == old.Id)));
        Assert.Equal(2, ReadVersion(bindings.Single(x => x.Id == current.Id)));
        output.WriteLine("Rotation: accepted v1 uses retained v1, new execution pins v2; no current/global fallback.");
    }

    [Fact]
    public async Task MissingBindingOrRetainedKeyCannotApplyOrCreateReceipt()
    {
        var execution = await RegisterAsync(ownerA, connectionA);
        configuration["AgentRuntimes:N8nAsync:Connections:0:CurrentVersion"] = "2";
        configuration["AgentRuntimes:N8nAsync:Connections:0:Keys:0:SecretPath"] = Path.Combine(directory, "not-provisioned.key");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await SendAsync(Body(execution, "missing-key", "not-applied"), keyA2));
        var unknown = JsonSerializer.Deserialize<N8nCallbackEvent>(Body(execution, "unknown", "not-applied"), Json)!;
        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(JsonSerializer.SerializeToUtf8Bytes(unknown with { CallbackCorrelationId = Guid.NewGuid() }, Json), keyA1));
        await AssertPendingAsync(execution.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingCallbacksUseIndependentTransactionsAndApplyOneReceipt(bool conflicting)
    {
        var execution = await RegisterAsync(ownerA, connectionA);
        barrier.Enabled = true;
        var firstBytes = Body(execution, "same-event", "first-result");
        var secondBytes = conflicting ? Body(execution, "same-event", "conflicting-result") : firstBytes;
        var first = SendAsync(firstBytes, keyA1);
        try
        {
            await barrier.FirstLockHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = SendAsync(secondBytes, keyA1);
            await barrier.SecondCommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var observer = new NpgsqlConnection(postgres.GetConnectionString());
            await observer.OpenAsync(deadline.Token);
            while (true)
            {
                await using var query = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND query LIKE '%FOR UPDATE%')", observer);
                if ((bool)(await query.ExecuteScalarAsync(deadline.Token))!) break;
                await Task.Delay(20, deadline.Token);
            }
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.Equal(2, barrier.Contexts.Count);
            Assert.Equal(2, barrier.Transactions.Count);
            barrier.Release.TrySetResult();
            Assert.Equal(HttpStatusCode.Accepted, await first);
            Assert.Equal(conflicting ? HttpStatusCode.Conflict : HttpStatusCode.OK, await second);
        }
        finally { barrier.Release.TrySetResult(); }
        await AssertTerminalAsync(execution.Id, "first-result", 1);
        Assert.Equal(1, transport.Count);
        output.WriteLine($"Concurrent callbacks conflicting={conflicting}: independent scopes=2, transactions=2; observed PostgreSQL lock wait before release; receipts=1, sequence=1, application=1.");
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static byte[] Body(ExternalExecution execution, string eventId, string result) => JsonSerializer.SerializeToUtf8Bytes(
        new N8nCallbackEvent(N8nCallbackEndpoints.Contract, execution.CallbackCorrelationId!.Value, execution.Id,
            execution.RuntimeConnectionId!.Value, eventId, "synthetic-upstream", "succeeded", result), Json);
    private static int ReadVersion(ExternalExecution execution) => execution.CallbackKeyVersion ?? 0;
    private void ConfigureKeys(int index, Guid owner, Guid connection, string reference, params (int Version, string File)[] versions)
    {
        var prefix = $"AgentRuntimes:N8nAsync:Connections:{index}";
        configuration[prefix + ":OwnerUserId"] = owner.ToString();
        configuration[prefix + ":ConnectionId"] = connection.ToString();
        configuration[prefix + ":KeyReference"] = reference;
        configuration[prefix + ":CurrentVersion"] = "1";
        for (var i = 0; i < versions.Length; i++)
        {
            configuration[$"{prefix}:Keys:{i}:Version"] = versions[i].Version.ToString(CultureInfo.InvariantCulture);
            configuration[$"{prefix}:Keys:{i}:SecretPath"] = Path.Combine(directory, versions[i].File);
        }
    }
    private async Task<ExternalExecution> RegisterAsync(Guid owner, Guid connection)
    {
        var now = DateTimeOffset.UtcNow;
        var message = Guid.NewGuid();
        var run = AgentRun.Create(Guid.NewGuid(), Guid.NewGuid(), owner, "callback-safety",
            new AgentSnapshot("Fixture", "fixture", null, 1, "Ai", Guid.NewGuid(), "Fixture", "fixture", 1,
                "deterministic", "[]", "[]", 100, 100, 1, 1, "N8n", connection), "synthetic", TestRunOutcome.Succeed, now);
        run.Begin(message, now);
        run.ReportStep(message, 1, "AI execution", RunStepStatus.Running, null, now);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.AgentRuns.Add(run); await db.SaveChangesAsync();
        var id = Guid.NewGuid();
        await scope.ServiceProvider.GetRequiredService<ExternalExecutionApplicationService>().RegisterAsync(new(
            id, run.Id, message, owner, 1, "N8n", connection, "operation", "callback-safety", id.ToString(),
            now.AddMinutes(5), N8nCallbackEndpoints.Contract), default);
        var execution = await db.ExternalExecutions.SingleAsync(x => x.Id == id);
        execution.MarkSubmitted("synthetic-upstream", now);
        await db.SaveChangesAsync();
        return execution;
    }
    private async Task<HttpStatusCode> SendAsync(byte[] bytes, string key)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes(stamp + ".").Concat(bytes).ToArray());
        using var request = new HttpRequestMessage(HttpMethod.Post, N8nCallbackEndpoints.Path);
        request.Content = new ByteArrayContent(bytes);
        request.Headers.Add("X-AiCC-Timestamp", stamp);
        request.Headers.Add("X-AiCC-Signature", Convert.ToHexStringLower(signature));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
    private async Task AssertPendingAsync(Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var execution = await db.ExternalExecutions.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(ExternalExecutionStatus.Submitted, execution.Status);
        Assert.Equal(AgentRunStatus.Running, (await db.AgentRuns.SingleAsync(x => x.Id == execution.AgentRunId)).Status);
        Assert.Empty(await db.Set<N8nCallbackReceipt>().Where(x => x.ExecutionId == id).ToArrayAsync());
    }
    private async Task AssertTerminalAsync(Guid id, string result, int receipts)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var execution = await db.ExternalExecutions.AsNoTracking().SingleAsync(x => x.Id == id);
        var run = await db.AgentRuns.Include(x => x.Steps).SingleAsync(x => x.Id == execution.AgentRunId);
        Assert.Equal(ExternalExecutionStatus.Succeeded, execution.Status);
        Assert.Equal(AgentRunStatus.Succeeded, run.Status);
        Assert.Equal(RunStepStatus.Succeeded, Assert.Single(run.Steps).Status);
        Assert.Equal(result, run.Result); Assert.Equal(result, execution.Result);
        Assert.Equal(1, execution.CallbackSequence);
        Assert.Equal(receipts, await db.Set<N8nCallbackReceipt>().CountAsync(x => x.ExecutionId == id));
    }
    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        barrier.Release.TrySetResult(); client?.Dispose();
        if (app is not null) await app.DisposeAsync();
        await postgres.DisposeAsync();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
    private sealed class CountingTransport : IRunTransport
    {
        private int count;
        public int Count => count;
        public Task QueueAsync(AgentRun run, Guid messageId, CancellationToken token) => throw new NotSupportedException();
        public Task PublishStatusAsync(AgentRun run, RunStep? step, DateTimeOffset occurredAt, CancellationToken token)
        { Interlocked.Increment(ref count); return Task.CompletedTask; }
    }
    private sealed class NoCancellation : IAgentRuntimeCancellationClient
    {
        public Task<bool> SupportsCancellationAsync(Guid owner, Guid connection, string type, CancellationToken token) => throw new NotSupportedException();
        public Task<ExternalRuntimeCancellationResult> CancelAsync(Guid owner, Guid connection, string type, string id, string key, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class CallbackLockBarrier : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public HashSet<Guid> Contexts { get; } = [];
        public HashSet<Guid> Transactions { get; } = [];
        public TaskCompletionSource FirstLockHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondCommandStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken token = default)
        {
            if (Enabled && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                lock (Contexts)
                {
                    Contexts.Add(data.Context!.ContextId.InstanceId);
                    Transactions.Add(data.Context.Database.CurrentTransaction!.TransactionId);
                }
                if (Interlocked.Increment(ref count) == 2) SecondCommandStarted.TrySetResult();
            }
            return ValueTask.FromResult(result);
        }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData data, DbDataReader result, CancellationToken token = default)
        {
            if (Enabled && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal) && count == 1)
            { FirstLockHeld.TrySetResult(); await Release.Task.WaitAsync(token); }
            return result;
        }
    }
}
