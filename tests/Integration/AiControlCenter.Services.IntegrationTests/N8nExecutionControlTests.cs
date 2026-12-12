using System.Net;
using System.Text.Json.Nodes;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

// Component regressions use a synthetic read-only workflow API; real API/JWT/Worker proof is in
// N8nGatewayWorkerE2eTests. The production execution control and PostgreSQL are never replaced here.
public sealed class N8nExecutionControlTests : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-n8n-control-" + Guid.NewGuid().ToString("N"));
    private readonly PublishedWorkflow handler = new();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "inspection.key"), "synthetic-inspection-key-not-a-real-credential");
        await postgres.StartAsync();
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.MigrateAsync();
    }

    [Fact]
    public async Task SyncGrantDoesNotTransferToAsyncContractAndAsyncRemainsDisabledByDefault()
    {
        await using var provider = Services();
        var original = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await control.SetAsync(original.OwnerUserId, original.Id, original.Version, true, default);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var connection = await db.AgentRuntimeConnections.SingleAsync();
        connection.Replace(connection.DisplayName, connection.Endpoint,
            "{\"contract\":\"aicontrolcenter.n8n-async.v2\",\"webhookPath\":\"webhook/aicontrolcenter-agent-async-v2\"}",
            null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.False((await control.GetAsync(connection, default)).Enabled);
        var error = await Assert.ThrowsAsync<N8nExecutionControlException>(() => control.SetAsync(
            connection.OwnerUserId, connection.Id, connection.Version, true, default));
        Assert.Equal("n8n_verification_not_configured", error.Code);
        var calls = 0;
        var result = await control.DispatchAsync(connection, _ => { calls++; return Task.FromResult(Success()); }, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AbsentGrantIncludingLegacyHealthyIsDeniedAndPersistedGrantSurvivesNewComposition()
    {
        AgentRuntimeConnection connection;
        await using (var provider = Services())
        {
            connection = await ConnectionAsync(provider);
            await using var scope = provider.CreateAsyncScope();
            var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
            Assert.False((await control.GetAsync(connection, default)).Enabled);
            var calls = 0;
            var denied = await control.DispatchAsync(connection, _ => { calls++; return Task.FromResult(Success()); }, default);
            Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, denied.DispatchEvidence);
            Assert.Equal(0, calls);
            await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        }
        await using var restarted = Services();
        await using var restartedScope = restarted.CreateAsyncScope();
        var restored = restartedScope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        Assert.True((await restored.GetAsync(connection, default)).Enabled);
        Assert.Equal(AgentRuntimeExecutionState.Succeeded,
            (await restored.DispatchAsync(connection, _ => Task.FromResult(Success()), default)).State);
        await restored.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, false, default);
        Assert.False((await restored.GetAsync(connection, default)).Enabled);
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("webhookPath")]
    [InlineData("contract")]
    [InlineData("credential")]
    public async Task ConfigurationChangeAndChangeBackNeverResurrectApproval(string changedField)
    {
        await using var provider = Services();
        var original = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await control.SetAsync(original.OwnerUserId, original.Id, original.Version, true, default);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var tracked = await db.AgentRuntimeConnections.SingleAsync();
        var originalConfig = tracked.ConfigurationJson;
        tracked.Replace(tracked.DisplayName,
            changedField == "endpoint" ? "http://n8n:5679" : tracked.Endpoint,
            changedField == "webhookPath" ? originalConfig.Replace("webhook/aicontrolcenter-agent-v1", "webhook/other", StringComparison.Ordinal)
                : changedField == "contract" ? originalConfig.Replace("n8n-webhook.v1", "n8n-webhook.v2", StringComparison.Ordinal) : originalConfig,
            changedField == "credential" ? "synthetic-new-protected-value" : null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.False((await control.GetAsync(tracked, default)).Enabled);
        var calls = 0;
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, (await control.DispatchAsync(tracked,
            _ => { calls++; return Task.FromResult(Success()); }, default)).DispatchEvidence);
        Assert.Equal(0, calls);
        tracked.Replace(tracked.DisplayName, original.Endpoint, originalConfig, null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.True(tracked.ConfigurationRevision > original.ConfigurationRevision);
        Assert.False((await control.GetAsync(tracked, default)).Enabled);
    }

    [Theory]
    [InlineData("draft-only")]
    [InlineData("extra-node")]
    [InlineData("no-jwt")]
    [InlineData("new-published-version")]
    public async Task PublishedContractDriftBlocksDispatchWithoutClaimingSuccess(string mode)
    {
        await using var provider = Services();
        var connection = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        handler.Mode = mode;
        var calls = 0;
        var result = await control.DispatchAsync(connection, _ => { calls++; return Task.FromResult(Success()); }, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("draft-only")]
    [InlineData("extra-node")]
    [InlineData("no-jwt")]
    public async Task HealthyOrClaimedVersionCannotApproveAnUnverifiedPublishedWorkflow(string mode)
    {
        await using var provider = Services();
        var connection = await ConnectionAsync(provider);
        handler.Mode = mode;
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await Assert.ThrowsAsync<N8nExecutionControlException>(() =>
            control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default));
        Assert.False((await control.GetAsync(connection, default)).Enabled);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .Set<N8nExecutionGrant>().ToArrayAsync());
    }

    [Theory]
    [InlineData("grant-migration")]
    [InlineData("admission-table")]
    public async Task MissingRequiredStorageIsTypedFailClosedBeforeAnyDispatch(string missing)
    {
        await using var provider = Services();
        var connection = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        if (missing == "grant-migration")
            await db.GetService<IMigrator>().MigrateAsync("20261119224454_AddN8nDispatchAdmissions");
        else await db.Database.ExecuteSqlRawAsync("DROP TABLE integrations.n8n_dispatch_admissions");
        var calls = 0;
        var result = await control.DispatchAsync(connection, _ => { calls++; return Task.FromResult(Success()); }, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal("n8n_execution_store_or_verification_unavailable", result.SafeErrorCode);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnreachableDatabaseCannotAuthorizeDispatch()
    {
        await using var provider = Services();
        var connection = await ConnectionAsync(provider);
        await using var offline = Services("Host=127.0.0.1;Port=1;Database=isolated;Username=fixture;Password=synthetic;Timeout=1");
        await using var scope = offline.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        Assert.False((await control.GetAsync(connection, default)).Enabled);
        var calls = 0;
        var denied = await control.DispatchAsync(connection, _ => { calls++; return Task.FromResult(Success()); }, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, denied.DispatchEvidence);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnexpectedFailureAfterEnteringDispatchCannotBecomeSafePredispatchRejection()
    {
        await using var provider = Services();
        var connection = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var result = await control.DispatchAsync(connection,
            _ => throw new InvalidOperationException("Synthetic post-boundary persistence failure"), default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Equal("n8n_dispatch_outcome_unknown", result.SafeErrorCode);
    }

    [Fact]
    public async Task RevocationWaitsForAdmittedDispatchLockThenBlocksTheNextDispatch()
    {
        await using var provider = Services();
        var connection = await ConnectionAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = control.DispatchAsync(connection, async token =>
        { entered.TrySetResult(); await release.Task.WaitAsync(token); return Success(); }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var revoke = control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, false, default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var observer = new NpgsqlConnection(postgres.GetConnectionString());
            await observer.OpenAsync(timeout.Token);
            var waiting = false;
            while (!waiting)
            {
                await using var query = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE wait_event_type='Lock'
                        AND query LIKE '%FOR NO KEY UPDATE%')
                    """, observer);
                waiting = (bool)(await query.ExecuteScalarAsync(timeout.Token))!;
                if (!waiting) await Task.Delay(20, timeout.Token);
            }
            // This assertion follows observed PostgreSQL lock contention, not an arbitrary delay.
            Assert.False(revoke.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AgentRuntimeExecutionState.Succeeded, (await dispatch).State);
        Assert.False((await revoke).Enabled);
        var calls = 0;
        var denied = await control.DispatchAsync(connection, _ => { calls++; return Task.FromResult(Success()); }, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, denied.DispatchEvidence);
        Assert.Equal(0, calls);
    }

    private static async Task<AgentRuntimeConnection> ConnectionAsync(ServiceProvider provider)
    {
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.N8n,
            "Synthetic", "http://n8n:5678", "synthetic-protected-secret", "sha256:synthetic",
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}", DateTimeOffset.UtcNow);
        connection.MarkHealth(AgentRuntimeConnectionStatus.Healthy, null, null, DateTimeOffset.UtcNow);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        db.Add(connection); await db.SaveChangesAsync(); return connection;
    }

    private ServiceProvider Services(string? database = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:IntegrationsDatabase"] = database ?? postgres.GetConnectionString(),
            ["DataProtection:KeysPath"] = directory,
            ["AgentRuntimes:AllowedHosts:0"] = "n8n",
            ["AgentRuntimes:N8nVerification:Deployments:0:Endpoint"] = "http://n8n:5678",
            ["AgentRuntimes:N8nVerification:Deployments:0:ApiKeyPath"] = Path.Combine(directory, "inspection.key"),
        }).Build());
        services.AddHttpClient("agent-runtime").ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static AgentRuntimeStartResult Success() => new(AgentRuntimeExecutionState.Succeeded,
        AgentRuntimeDispatchEvidence.TransportAccepted, "synthetic-1", "synthetic-result", null, null, null);

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        await postgres.DisposeAsync();
        handler.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class PublishedWorkflow : HttpMessageHandler
    {
        public string Mode { get; set; } = "valid";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.True(request.Headers.Contains("X-N8N-API-KEY"));
            Assert.Null(request.Headers.Authorization);
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json")))!;
            root["active"] = true;
            root["activeVersionId"] = Mode == "new-published-version" ? "other-version" : "published-fixture-v1";
            root["activeVersion"] = new JsonObject
            {
                ["versionId"] = root["activeVersionId"]!.DeepClone(),
                ["nodes"] = root["nodes"]!.DeepClone(),
                ["connections"] = root["connections"]!.DeepClone(),
            };
            if (Mode == "draft-only") root["activeVersion"] = null;
            if (Mode == "extra-node") root["activeVersion"]!["nodes"]!.AsArray().Add(new JsonObject { ["type"] = "untrusted" });
            if (Mode == "no-jwt") root["activeVersion"]!["nodes"]![0]!["parameters"]!["authentication"] = "none";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(root.ToJsonString()) });
        }
        private static string RepositoryRoot()
        {
            var path = new DirectoryInfo(AppContext.BaseDirectory);
            while (path is not null && !File.Exists(Path.Combine(path.FullName, "AiControlCenter.sln"))) path = path.Parent;
            return path!.FullName;
        }
    }
}
