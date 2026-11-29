using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AiControlCenter.Integrations.Api;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

// Real PostgreSQL/control/authorization; synthetic HTTP transport only in these component regressions.
// Application-image Gateway/Worker + real Hermes evidence is recorded separately in acceptance.
public sealed class HermesExecutionControlTests : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-hermes-control-" + Guid.NewGuid().ToString("N"));
    private readonly HttpFixture fixture = new();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        await postgres.StartAsync();
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.MigrateAsync();
    }

    [Fact]
    public async Task HealthyWithoutGrantIsBlockedAndApprovalSurvivesRestartWithoutChangingVerification()
    {
        AgentRuntimeConnection connection;
        await using (var provider = Services())
        {
            connection = await Connection(provider);
            await using var scope = provider.CreateAsyncScope();
            var control = scope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
            var service = scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>();
            Assert.False((await control.GetAsync(connection, default)).Enabled);
            await Assert.ThrowsAsync<HermesExecutionControlException>(() =>
                service.ResolveAsync(connection.OwnerUserId, connection.Id, AgentRuntimeKind.Hermes, default));
            Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, (await control.DispatchAsync(connection,
                _ => throw new InvalidOperationException("must not dispatch"), default)).DispatchEvidence);
            await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        }
        await using var restarted = Services();
        await using var restartedScope = restarted.CreateAsyncScope();
        var resolved = await restartedScope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>()
            .ResolveAsync(connection.OwnerUserId, connection.Id, AgentRuntimeKind.Hermes, default);
        var capabilities = await resolved.Adapter.GetCapabilitiesAsync(resolved.Connection, resolved.Secret, default);
        Assert.True(capabilities.ControlledExecutionEnabled);
        Assert.False(capabilities.VerifiedContract);
        Assert.True(capabilities.Experimental);
        Assert.Equal(0, fixture.Posts);
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("configuration")]
    [InlineData("credential")]
    public async Task ChangesInvalidateApprovalEvenAfterChangingBack(string field)
    {
        await using var provider = Services();
        var original = await Connection(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
        await control.SetAsync(original.OwnerUserId, original.Id, original.Version, true, default);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        db.ChangeTracker.Clear();
        var current = await db.AgentRuntimeConnections.SingleAsync();
        current.Replace(current.DisplayName, field == "endpoint" ? "http://hermes:8643" : current.Endpoint,
            field == "configuration" ? "{\"route\":\"changed\"}" : current.ConfigurationJson,
            field == "credential" ? "synthetic-replacement-protected-payload" : null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.False((await control.GetAsync(current, default)).Enabled);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted,
            (await control.DispatchAsync(current, _ => throw new InvalidOperationException("must not dispatch"), default)).DispatchEvidence);
        current.Replace(current.DisplayName, original.Endpoint, original.ConfigurationJson, null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.False((await control.GetAsync(current, default)).Enabled);
        Assert.Equal(0, fixture.Posts);
    }

    [Fact]
    public async Task OwnerAndConnectionIsolationAndHermesOnlyApproval()
    {
        await using var provider = Services();
        var connection = await Connection(provider);
        var second = await Connection(provider, connection.OwnerUserId);
        var n8n = await Connection(provider, connection.OwnerUserId, AgentRuntimeKind.N8n);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        Assert.False((await control.GetAsync(second, default)).Enabled);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => control.SetAsync(Guid.NewGuid(), connection.Id,
            connection.Version, false, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => control.SetAsync(n8n.OwnerUserId, n8n.Id,
            n8n.Version, true, default));
        Assert.True((await control.GetAsync(connection, default)).Enabled);
    }

    [Theory]
    [InlineData("Developer", false, 403)]
    [InlineData("Admin", true, 404)]
    public async Task ApprovalApiRejectsNonAdminAndForeignAdmin(string role, bool foreign, int expected)
    {
        await using var provider = Services();
        var connection = await Connection(provider);
        await using var factory = new WebApplicationFactory<IntegrationsApiMarker>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:IntegrationsDatabase", postgres.GetConnectionString())
                .UseSetting("Authentication:PublicKeyPath", TestJwtTokenFactory.PublicKeyPath)
                .UseSetting("DataProtection:KeysPath", directory)
                .UseSetting("InternalGrpc:ApiKey", "synthetic-worker-hermes-authorization-only")
                .UseSetting("AgentRuntimes:AllowedHosts:0", "hermes");
            builder.ConfigureServices(services => services.AddHttpClient("agent-runtime")
                .ConfigurePrimaryHttpMessageHandler(() => fixture));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwtTokenFactory.Issue(foreign ? Guid.NewGuid() : connection.OwnerUserId, role));
        using var response = await client.PutAsJsonAsync($"/v1/agent-runtimes/{connection.Id}/hermes-execution",
            new { enabled = true, version = connection.Version });
        Assert.Equal(expected, (int)response.StatusCode);
        await using var scope = provider.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<HermesExecutionGrant>().ToArrayAsync());
        Assert.Equal(0, fixture.Posts);
    }

    [Fact]
    public async Task QueuedOperationWaitsOnBarrierUntilCommittedRevokeAndNeverDispatches()
    {
        await using var provider = Services();
        var connection = await Connection(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var job = Task.Run(async () =>
        {
            queued.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await using var workerScope = provider.CreateAsyncScope();
            return await workerScope.ServiceProvider.GetRequiredService<IHermesExecutionControl>().DispatchAsync(connection,
                _ => { Interlocked.Increment(ref calls); return Task.FromResult(Success()); }, default);
        });
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await control.SetAsync(connection.OwnerUserId, connection.Id, await Version(provider, connection.Id), false, default);
        release.SetResult();
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, (await job).DispatchEvidence);
        Assert.Equal(0, calls);
        // Accepted executions still reconcile by owner/connection after revoke; no Start is called.
        var observer = await scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>()
            .ResolveForObservationAsync(connection.OwnerUserId, connection.Id, AgentRuntimeKind.Hermes, default);
        Assert.Equal(AgentRuntimeExecutionState.Succeeded,
            (await observer.Adapter.GetStatusAsync(observer.Connection, observer.Secret, "synthetic-accepted", default)).State);
        await Assert.ThrowsAsync<HermesExecutionControlException>(() => scope.ServiceProvider
            .GetRequiredService<AgentRuntimeConnectionService>().ResolveAsync(connection.OwnerUserId,
                connection.Id, AgentRuntimeKind.Hermes, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingMigrationOrOfflineStoreFailsClosed(bool offline)
    {
        await using var provider = Services();
        var connection = await Connection(provider);
        if (!offline)
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().GetService<IMigrator>()
                .MigrateAsync("20261122162957_AddN8nExecutionGrants");
        }
        await using var checkedProvider = Services(offline
            ? "Host=127.0.0.1;Port=1;Database=fixture;Username=synthetic;Password=synthetic;Timeout=1" : null);
        await using var checkedScope = checkedProvider.CreateAsyncScope();
        var control = checkedScope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
        Assert.Equal("hermes_execution_store_unavailable", (await control.GetAsync(connection, default)).Code);
        var result = await control.DispatchAsync(connection,
            _ => throw new InvalidOperationException("must not dispatch"), default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("hermes_execution_store_unavailable", result.SafeErrorCode);
    }

    [Fact]
    public async Task AdmittedDispatchKeepsLockUntilAcceptanceThenCommittedRevokeDeniesTheNextStart()
    {
        await using var provider = Services();
        var connection = await Connection(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = control.DispatchAsync(connection, async token =>
        {
            entered.SetResult(); await release.Task.WaitAsync(token); return Success();
        }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var revoke = control.SetAsync(connection.OwnerUserId, connection.Id, await Version(provider, connection.Id), false, default);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var observer = new NpgsqlConnection(postgres.GetConnectionString());
            await observer.OpenAsync(deadline.Token);
            var waiting = false;
            while (!waiting)
            {
                await using var query = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE wait_event_type='Lock'
                        AND query LIKE '%FOR NO KEY UPDATE%')
                    """, observer);
                waiting = (bool)(await query.ExecuteScalarAsync(deadline.Token))!;
                if (!waiting) await Task.Delay(20, deadline.Token);
            }
            Assert.False(revoke.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AgentRuntimeDispatchEvidence.TransportAccepted, (await first).DispatchEvidence);
        Assert.False((await revoke).Enabled);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, (await control.DispatchAsync(connection,
            _ => throw new InvalidOperationException("must not redispatch"), default)).DispatchEvidence);
    }

    [Fact]
    public async Task PostBoundaryUnknownRemainsAmbiguousAndApprovalContainsNoSecret()
    {
        await using var provider = Services();
        var connection = await Connection(provider);
        await using var scope = provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IHermesExecutionControl>();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var result = await control.DispatchAsync(connection, _ => throw new IOException("synthetic transport failure"), default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        var grant = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .Set<HermesExecutionGrant>().AsNoTracking().SingleAsync();
        var serialized = System.Text.Json.JsonSerializer.Serialize(grant);
        Assert.DoesNotContain("synthetic-runtime-secret", serialized);
        Assert.DoesNotContain(connection.ProtectedSecret!, serialized);
        Assert.Equal(64, grant.ConfigurationHash.Length);
    }

    private ServiceProvider Services(string? database = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:IntegrationsDatabase"] = database ?? postgres.GetConnectionString(),
            ["DataProtection:KeysPath"] = directory,
            ["AgentRuntimes:AllowedHosts:0"] = "hermes",
        }).Build());
        services.AddScoped<AgentRuntimeConnectionService>();
        services.AddHttpClient("agent-runtime").ConfigurePrimaryHttpMessageHandler(() => fixture);
        return services.BuildServiceProvider(validateScopes: true);
    }
    private static async Task<AgentRuntimeConnection> Connection(ServiceProvider provider, Guid? owner = null,
        AgentRuntimeKind runtime = AgentRuntimeKind.Hermes)
    {
        await using var scope = provider.CreateAsyncScope();
        var id = Guid.NewGuid(); var user = owner ?? Guid.NewGuid();
        var protector = scope.ServiceProvider.GetRequiredService<IProviderCredentialProtector>();
        var secret = protector.ProtectRuntimeSecret("synthetic-runtime-secret", new(runtime, user, id, 1));
        var connection = AgentRuntimeConnection.Create(id, user, runtime, "Synthetic " + id.ToString("N"), "http://hermes:8642",
            secret, "sha256:synthetic", "{}", DateTimeOffset.UtcNow);
        connection.MarkHealth(AgentRuntimeConnectionStatus.Healthy, null, null, DateTimeOffset.UtcNow);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        db.Add(connection); await db.SaveChangesAsync(); return connection;
    }
    private static async Task<uint> Version(ServiceProvider provider, Guid id)
    {
        await using var scope = provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .AgentRuntimeConnections.AsNoTracking().SingleAsync(x => x.Id == id)).Version;
    }
    private static AgentRuntimeStartResult Success() => new(AgentRuntimeExecutionState.Submitted,
        AgentRuntimeDispatchEvidence.TransportAccepted, "synthetic-accepted", null, null, null, null);
    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        await postgres.DisposeAsync(); fixture.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
    private sealed class HttpFixture : HttpMessageHandler
    {
        public int Posts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post) Interlocked.Increment(ref Posts);
            var json = request.RequestUri!.AbsolutePath.EndsWith("capabilities", StringComparison.Ordinal)
                ? "{\"features\":{\"run_submission\":true,\"run_status\":true,\"run_stop\":true}}"
                : request.RequestUri.AbsolutePath.Contains("/runs/", StringComparison.Ordinal)
                    ? "{\"status\":\"completed\",\"output\":\"synthetic-result\"}" : "{\"status\":\"ok\"}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
