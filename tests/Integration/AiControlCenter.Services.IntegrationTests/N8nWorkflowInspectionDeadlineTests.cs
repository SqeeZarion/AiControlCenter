using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

namespace AiControlCenter.Services.IntegrationTests;

// Real TCP headers/unfinished body and real PostgreSQL; execution control/verifier are production DI.
public sealed class N8nWorkflowInspectionDeadlineTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string FixtureHost = "n8n-inspection";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(25);
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-n8n-inspection-" + Guid.NewGuid().ToString("N"));
    private readonly StalledBody stalled = new();
    private WebApplication? server;
    private ServiceProvider? provider;
    private bool stall;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "inspection.key"), "synthetic-read-only-inspection-key");
        await postgres.StartAsync();
        var builder = WebApplication.CreateBuilder();
        // Do not inherit application Kestrel endpoints from copied appsettings/environment.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MinResponseDataRate = null;
        });
        server = builder.Build();
        server.MapGet("/api/v1/workflows/AiCCN8nWebhookV1", async context =>
        {
            Assert.True(context.Request.Headers.ContainsKey("X-N8N-API-KEY"));
            context.Response.ContentType = "application/json";
            if (!Volatile.Read(ref stall))
            {
                await context.Response.WriteAsync(PublishedWorkflow());
                return;
            }
            context.Response.Headers["X-Fixture-Stalled"] = "true";
            await context.Response.StartAsync();
            await context.Response.WriteAsync("{");
            await context.Response.Body.FlushAsync();
            stalled.HeadersSent.TrySetResult();
            // Intentionally do not complete the body on RequestAborted: revoke must work while
            // this fixture is still holding its response open. Only test cleanup releases it.
            await stalled.Release.Task;
            context.Abort();
            stalled.HandlerFinished.TrySetResult();
        });
        server.MapPost("/webhook/aicontrolcenter-agent-v1", () =>
        {
            Interlocked.Increment(ref stalled.WebhookCalls);
            return Results.StatusCode(500);
        });
        await server.StartAsync();
        var port = new Uri(server.Urls.Single()).Port;
        var endpoint = $"http://{FixtureHost}:{port}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:IntegrationsDatabase"] = postgres.GetConnectionString(),
            ["DataProtection:KeysPath"] = directory,
            ["AgentRuntimes:AllowedHosts:0"] = FixtureHost,
            ["AgentRuntimes:N8nVerification:Deployments:0:Endpoint"] = endpoint,
            ["AgentRuntimes:N8nVerification:Deployments:0:ApiKeyPath"] = Path.Combine(directory, "inspection.key"),
        }).Build());
        services.AddHttpClient("agent-runtime").ConfigurePrimaryHttpMessageHandler(() => new ObserveBody(stalled)
        {
            InnerHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = async (context, token) =>
                {
                    Assert.Equal(FixtureHost, context.DnsEndPoint.Host);
                    Assert.Equal(port, context.DnsEndPoint.Port);
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(IPAddress.Loopback, port, token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                },
            },
        });
        provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        await db.Database.MigrateAsync();
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.N8n,
            "Synthetic deadline fixture", endpoint, "synthetic-protected-value", "sha256:synthetic",
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}", DateTimeOffset.UtcNow);
        db.Add(connection);
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InspectionOwnDeadlinePreservesGrantAndReleasesLockBeforeBodyCompletes(bool existingGrant)
    {
        await using var scope = provider!.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        var connection = await ConnectionAsync();
        if (existingGrant)
            await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var before = await GrantAsync();
        Volatile.Write(ref stall, true);
        // The watchdog only bounds the test's await; it NEVER cancels the production operation.
        var operation = control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, CancellationToken.None);
        try
        {
            await stalled.HeadersSent.Task.WaitAsync(Watchdog);
            await stalled.ReadStarted.Task.WaitAsync(Watchdog);
            var error = await Assert.ThrowsAsync<N8nExecutionControlException>(() => operation.WaitAsync(Watchdog));
            Assert.Equal("n8n_workflow_inspection_timeout", error.Code);
            Assert.Equal(before, await GrantAsync());
            await AssertDisposedAndRevokeAsync(connection);
            output.WriteLine($"Inspection internal timeout; caller token=None; existing grant={existingGrant}; grant unchanged; response/stream disposed; separate revoke succeeded before body release; webhook=0.");
        }
        finally { await FinishOperationAsync(operation); }
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsInternalInspectionTimeout()
    {
        await using var scope = provider!.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        var connection = await ConnectionAsync();
        await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, default);
        var before = await GrantAsync();
        Volatile.Write(ref stall, true);
        using var caller = new CancellationTokenSource();
        var operation = control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version, true, caller.Token);
        try
        {
            await stalled.ReadStarted.Task.WaitAsync(Watchdog);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
            Assert.Equal(before, await GrantAsync());
            await AssertDisposedAndRevokeAsync(connection);
            output.WriteLine("Caller cancellation remained OperationCanceledException, not an internal timeout; grant unchanged; separate revoke succeeded; webhook=0.");
        }
        finally { await FinishOperationAsync(operation); }
    }

    private async Task AssertDisposedAndRevokeAsync(AgentRuntimeConnection connection)
    {
        await stalled.ContentDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stalled.StreamDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stalled.Release.Task.IsCompleted);
        Assert.False(stalled.HandlerFinished.Task.IsCompleted);
        // An independent request/DbContext/transaction cannot acquire this row if SetAsync leaked its lock.
        await using var request = provider!.CreateAsyncScope();
        var control = request.ServiceProvider.GetRequiredService<IN8nExecutionControl>();
        var revoked = await control.SetAsync(connection.OwnerUserId, connection.Id, connection.Version,
            false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(revoked.Enabled);
        Assert.False(stalled.Release.Task.IsCompleted);
        Assert.False(stalled.HandlerFinished.Task.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref stalled.WebhookCalls));
        await using var dbScope = provider!.CreateAsyncScope();
        var db = dbScope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        Assert.Empty(await db.Set<N8nDispatchAdmission>().ToArrayAsync());
    }

    private async Task<AgentRuntimeConnection> ConnectionAsync()
    {
        await using var scope = provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .AgentRuntimeConnections.AsNoTracking().SingleAsync();
    }

    private async Task<string?> GrantAsync()
    {
        await using var scope = provider!.CreateAsyncScope();
        var grant = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .Set<N8nExecutionGrant>().AsNoTracking().SingleOrDefaultAsync();
        return grant is null ? null : JsonSerializer.Serialize(grant);
    }

    private async Task FinishOperationAsync(Task operation)
    {
        stalled.Release.TrySetResult();
        try { await operation.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { /* Observe RED-path failure without exposing raw transport output. */ }
    }

    public async Task DisposeAsync()
    {
        stalled.Release.TrySetResult();
        if (provider is not null) await provider.DisposeAsync();
        if (server is not null) await server.DisposeAsync();
        await postgres.DisposeAsync();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static string PublishedWorkflow()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AiControlCenter.sln"))) root = root.Parent;
        var workflow = JsonNode.Parse(File.ReadAllText(Path.Combine(root!.FullName,
            "docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json")))!;
        workflow["active"] = true;
        workflow["activeVersionId"] = "published-deadline-fixture-v1";
        workflow["activeVersion"] = new JsonObject
        {
            ["versionId"] = "published-deadline-fixture-v1",
            ["nodes"] = workflow["nodes"]!.DeepClone(),
            ["connections"] = workflow["connections"]!.DeepClone(),
        };
        return workflow.ToJsonString();
    }

    private sealed class StalledBody
    {
        public TaskCompletionSource HeadersSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HandlerFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContentDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StreamDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WebhookCalls;
    }

    private sealed class ObserveBody(StalledBody state) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (response.Headers.Contains("X-Fixture-Stalled"))
                response.Content = new ObservedContent(response.Content, state);
            return response;
        }
    }

    private sealed class ObservedContent : HttpContent
    {
        private readonly HttpContent inner;
        private readonly StalledBody state;
        public ObservedContent(HttpContent inner, StalledBody state)
        {
            this.inner = inner; this.state = state;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token) =>
            new ObservedStream(await inner.ReadAsStreamAsync(token), state);
        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => inner.CopyToAsync(stream);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); state.ContentDisposed.TrySetResult(); }
            base.Dispose(disposing);
        }
    }

    private sealed class ObservedStream(Stream inner, StalledBody state) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        { state.ReadStarted.TrySetResult(); return inner.Read(buffer, offset, count); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { state.ReadStarted.TrySetResult(); return inner.ReadAsync(buffer, token); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); state.StreamDisposed.TrySetResult(); }
            base.Dispose(disposing);
        }
    }
}
