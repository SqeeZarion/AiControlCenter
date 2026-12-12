using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Transactions;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class N8nDurableAdmissionTests : IAsyncLifetime
{
    private const string TestSecret = "synthetic-n8n-signing-secret-for-tests-only";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine")
        .WithDatabase("n8n_admission_tests").Build();

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await using var provider = Provider(new EchoHandler());
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.MigrateAsync();
    }

    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task IndependentInstancesAdmitOneConcurrentDispatchAndReplayTheSameResult()
    {
        var handler = new EchoHandler(block: true);
        var claims = new AdmissionObserver();
        await using var first = Provider(handler, claims);
        await using var second = Provider(handler, claims);
        var connection = await ConnectionAsync(first);
        var request = Request(connection);
        await using var scopeA = first.CreateAsyncScope();
        await using var scopeB = second.CreateAsyncScope();
        var a = Adapter(scopeA).StartAsync(connection, TestSecret, request, default);
        var b = Adapter(scopeB).StartAsync(connection, TestSecret, request, default);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await claims.BothClaimsFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using (var observer = first.CreateAsyncScope())
        {
            var records = await observer.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                .Set<N8nDispatchAdmission>().AsNoTracking().ToArrayAsync();
            Assert.Equal("OutcomeUnknown", Assert.Single(records).Status);
            Assert.Null(records[0].ResultJson);
        }
        handler.Release.TrySetResult();
        var results = await Task.WhenAll(a, b);

        Assert.Equal(1, handler.Calls);
        Assert.All(results, result => Assert.Equal(AgentRuntimeExecutionState.Succeeded, result.State));
        Assert.Equal(results[0], results[1]);
    }

    [Fact]
    public async Task NewProcessCompositionReplaysCompletedResultFromTheSameDatabase()
    {
        var handler = new EchoHandler();
        AgentRuntimeConnection connection;
        AgentRuntimeStartRequest request;
        AgentRuntimeStartResult result;
        await using (var first = Provider(handler))
        {
            connection = await ConnectionAsync(first);
            request = Request(connection);
            await using var scope = first.CreateAsyncScope();
            result = await Adapter(scope).StartAsync(connection, TestSecret, request, default);
        }
        await using var restarted = Provider(handler);
        await using var newScope = restarted.CreateAsyncScope();
        var replay = await Adapter(newScope).StartAsync(connection, TestSecret, request, default);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(result, replay);
    }

    [Fact]
    public async Task LostResponseAfterAcceptanceStaysAmbiguousAcrossRestartWithoutRedispatch()
    {
        var handler = new EchoHandler(loseResponse: true);
        await using var first = Provider(handler);
        var connection = await ConnectionAsync(first);
        var request = Request(connection);
        await using (var scope = first.CreateAsyncScope())
        {
            var result = await Adapter(scope).StartAsync(connection, TestSecret, request, default);
            Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        }
        await using var restarted = Provider(handler);
        await using var next = restarted.CreateAsyncScope();
        var replay = await Adapter(next).StartAsync(connection, TestSecret, request, default);

        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, replay.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, replay.DispatchEvidence);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ChangedContentUnderTheSameKeyIsATypedConflictWithoutAnotherDispatch()
    {
        var handler = new EchoHandler();
        await using var provider = Provider(handler);
        var connection = await ConnectionAsync(provider);
        var request = Request(connection);
        await using var scope = provider.CreateAsyncScope();
        await Adapter(scope).StartAsync(connection, TestSecret, request, default);
        var conflict = await Adapter(scope).StartAsync(connection, TestSecret,
            request with { Input = "different deterministic input" }, default);

        Assert.Equal("n8n_idempotency_conflict", conflict.SafeErrorCode);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, conflict.DispatchEvidence);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OwnersAndConnectionsHaveSeparateAdmissionNamespaces()
    {
        var handler = new EchoHandler();
        await using var provider = Provider(handler);
        var one = await ConnectionAsync(provider);
        var two = await ConnectionAsync(provider, one.OwnerUserId);
        var otherOwner = await ConnectionAsync(provider);
        var sharedKey = Guid.NewGuid().ToString("N");
        foreach (var connection in new[] { one, two, otherOwner })
        {
            await using var scope = provider.CreateAsyncScope();
            var result = await Adapter(scope).StartAsync(connection, TestSecret,
                Request(connection) with { IdempotencyKey = sharedKey }, default);
            Assert.Equal(AgentRuntimeExecutionState.Succeeded, result.State);
        }
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task OrphanedClaimAfterCrashIsNeverReclaimedEvenAfterRestart()
    {
        var handler = new EchoHandler();
        await using var first = Provider(handler);
        var connection = await ConnectionAsync(first);
        var request = Request(connection);
        await using (var scope = first.CreateAsyncScope())
        {
            await Adapter(scope).StartAsync(connection, TestSecret, request, default);
            // Fixture state at the crash window: admission committed, result commit never happened.
            await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.ExecuteSqlRawAsync(
                "UPDATE integrations.n8n_dispatch_admissions SET result_json=NULL, status='OutcomeUnknown', completed_at=NULL");
        }
        await using var restarted = Provider(handler);
        await using var next = restarted.CreateAsyncScope();
        var replay = await Adapter(next).StartAsync(connection, TestSecret, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, replay.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, replay.DispatchEvidence);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task FailedAdmissionCannotDispatchAndMigrationRollsBackAndReapplies()
    {
        var handler = new EchoHandler();
        await using var provider = Provider(handler);
        var connection = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261112125253_AddAgentRuntimeConnections");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Adapter(scope)
            .StartAsync(connection, TestSecret, Request(connection), default));
        Assert.Equal(0, handler.Calls);
        await db.Database.MigrateAsync();
        Assert.Equal(AgentRuntimeExecutionState.Succeeded,
            (await Adapter(scope).StartAsync(connection, TestSecret, Request(connection), default)).State);
    }

    [Fact]
    public async Task ForeignOwnerCannotUseAnotherConnectionsAdmissionNamespace()
    {
        var handler = new EchoHandler();
        await using var provider = Provider(handler);
        var connection = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var result = await Adapter(scope).StartAsync(connection, TestSecret,
            Request(connection) with { OwnerUserId = Guid.NewGuid() }, default);
        Assert.Equal("n8n_admission_invalid", result.SafeErrorCode);
        Assert.Equal(0, handler.Calls);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .Set<N8nDispatchAdmission>().ToArrayAsync());
    }

    [Fact]
    public async Task CallerTransactionRollbackCannotEraseThePreDispatchClaimOrResult()
    {
        var handler = new EchoHandler();
        await using var provider = Provider(handler);
        var connection = await ConnectionAsync(provider);
        var request = Request(connection);
        using (var caller = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var scope = provider.CreateAsyncScope();
            Assert.Equal(AgentRuntimeExecutionState.Succeeded,
                (await Adapter(scope).StartAsync(connection, TestSecret, request, default)).State);
            // Intentionally no Complete(): the caller rolls back, the independent admission must survive.
        }
        await using var next = provider.CreateAsyncScope();
        Assert.Equal(AgentRuntimeExecutionState.Succeeded,
            (await Adapter(next).StartAsync(connection, TestSecret, request, default)).State);
        Assert.Equal(1, handler.Calls);
    }

    private ServiceProvider Provider(HttpMessageHandler handler, DbCommandInterceptor? observer = null) =>
        Services(postgres.GetConnectionString(), handler, observer);

    internal static ServiceProvider Services(string database, HttpMessageHandler? handler = null,
        DbCommandInterceptor? observer = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:IntegrationsDatabase"] = database,
                ["DataProtection:KeysPath"] = Path.Combine(Path.GetTempPath(), "aicc-n8n-test-keys-unused"),
                ["AgentRuntimes:AllowedHosts:0"] = "n8n",
            }).Build());
        // These component regressions isolate durable admission. The Gateway E2E uses the real
        // IN8nExecutionControl and actual Admin authorization instead of this test-only pass-through.
        services.AddScoped<IN8nExecutionControl, AdmissionComponentControl>();
        if (handler is not null)
            services.AddHttpClient("agent-runtime").ConfigurePrimaryHttpMessageHandler(() => handler);
        if (observer is not null)
            services.AddDbContext<IntegrationsDbContext>(options => options.AddInterceptors(observer));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class AdmissionComponentControl : IN8nExecutionControl
    {
        public Task<N8nExecutionAccess> GetAsync(AgentRuntimeConnection connection, CancellationToken token) =>
            Task.FromResult(new N8nExecutionAccess(false, "component_fixture"));
        public Task<N8nExecutionAccess> SetAsync(Guid owner, Guid connection, uint version, bool enabled, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<AgentRuntimeStartResult> DispatchAsync(AgentRuntimeConnection connection,
            Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch, CancellationToken token) => dispatch(token);
    }

    internal static IAgentRuntimeAdapter Adapter(AsyncServiceScope scope) => scope.ServiceProvider
        .GetServices<IAgentRuntimeAdapter>().Single(adapter => adapter.RuntimeType == AgentRuntimeKind.N8n);

    internal static async Task<AgentRuntimeConnection> ConnectionAsync(ServiceProvider provider,
        Guid? owner = null, string endpoint = "http://n8n:5678")
    {
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), owner ?? Guid.NewGuid(),
            AgentRuntimeKind.N8n, "Fixture " + Guid.NewGuid().ToString("N"), endpoint, null, null,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}",
            DateTimeOffset.UtcNow);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        db.AgentRuntimeConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection;
    }

    internal static AgentRuntimeStartRequest Request(AgentRuntimeConnection connection) => new(
        connection.OwnerUserId, Guid.NewGuid(), 1, Guid.NewGuid().ToString("N"),
        Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "deterministic fixture only", null,
        DateTimeOffset.UtcNow.AddMinutes(1), null, null);

    private sealed class EchoHandler(bool block = false, bool loseResponse = false) : HttpMessageHandler
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var id = Interlocked.Increment(ref calls);
            Entered.TrySetResult();
            if (block) await Release.Task.WaitAsync(token);
            if (loseResponse) throw new HttpRequestException("Synthetic response loss after fixture acceptance.");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    contractVersion = body.GetProperty("contractVersion").GetString(),
                    correlationId = body.GetProperty("correlationId").GetString(),
                    idempotencyKey = body.GetProperty("idempotencyKey").GetString(),
                    runtimeConnectionReference = body.GetProperty("runtimeConnectionReference").GetString(),
                    executionId = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    status = "succeeded",
                    output = "deterministic fixture result",
                    workflowVersion = "1.0.0",
                })),
            };
        }
    }

    private sealed class AdmissionObserver : DbCommandInterceptor
    {
        private int claims;
        public TaskCompletionSource BothClaimsFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO integrations.n8n_dispatch_admissions", StringComparison.Ordinal)
                && Interlocked.Increment(ref claims) == 2) BothClaimsFinished.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }
}
