using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiControlCenter.Contracts.V1;
using AiControlCenter.ControlPlane.Api;
using AiControlCenter.ControlPlane.Infrastructure.Persistence;
using AiControlCenter.Gateway;
using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Identity.Api;
using AiControlCenter.Identity.Infrastructure.Persistence;
using AiControlCenter.Integrations.Api;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using AiControlCenter.Orchestrator.Api;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using AiControlCenter.Worker.Service;
using AiControlCenter.Worker.Service.Messaging;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit.Abstractions;

namespace AiControlCenter.Services.IntegrationTests;

// Real application entry points on TCP Kestrel, real JWT, RabbitMQ, Worker, gRPC,
// PostgreSQL and production OpenClaw protocol session -> controlled TLS/WSS double.
// NOT application-image Compose or an unmodified production admission-path proof.
// A strictly scoped TEST-HOST-ONLY Start/selection bridge is necessary while the
// public OpenClaw adapter is Unsupported. No Verified/capability flags are changed.
public sealed class OpenClawGatewayWorkerRecoveryE2eTests(ITestOutputHelper output) : IAsyncLifetime, IAsyncDisposable
{
    private const string Queue = "aicontrolcenter-worker-agent-runs-v1";
    private const string Email = "openclaw-recovery@example.test";
    private const string InitialPassword = "Synthetic-Recovery-Initial-123!";
    private const string Password = "Synthetic-Recovery-Changed-456!";
    private const string FixtureSystemPrompt = "Internal recovery fixture; NOT a supported OpenClaw system override.";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly RabbitMqContainer rabbit = new RabbitMqBuilder("rabbitmq:4.1.4-management-alpine")
        .WithUsername("recovery_fixture").WithPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))).Build();
    private readonly OpenClawRecoveryWssFixture wss = new();
    private readonly BridgeState bridge = new();
    private readonly WorkerTrace trace = new();
    private readonly List<IAsyncDisposable> hosts = [];
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-oc-gw-recovery-" + Guid.NewGuid().ToString("N"));
    private Host<GatewayMarker> gateway = null!;
    private Host<IntegrationsApiMarker> integrations = null!;
    private Host<WorkerServiceMarker> worker = null!;
    private HttpClient client = null!;
    private AgentRuntimeConnectionDto connection = null!;
    private Guid agentId;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly string[] RecoveredCalls = ["Start", "ReadPersistedExecution", "GetStatus", "GetStatus"];
    private static readonly string[] UnknownCalls = ["Start", "ReadPersistedExecution"];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        using (var rsa = RSA.Create(2048))
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "public.pem"), rsa.ExportSubjectPublicKeyInfoPem());
            await File.WriteAllTextAsync(Path.Combine(directory, "private.pem"), rsa.ExportPkcs8PrivateKeyPem());
        }
        await Task.WhenAll(postgres.StartAsync(), rabbit.StartAsync(), wss.StartAsync());
        await using (var db = new IntegrationsDbContext(Options<IntegrationsDbContext>("integrations")))
        {
            await db.Database.MigrateAsync();
            Assert.Contains("20261129195611_AddOpenClawInternalBindings", await db.Database.GetAppliedMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
        }
        await using (var db = new IdentityDbContext(Options<IdentityDbContext>("identity"))) await db.Database.MigrateAsync();
        await using (var db = new ControlPlaneDbContext(Options<ControlPlaneDbContext>("control_plane"))) await db.Database.MigrateAsync();
        await using (var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator")))
        {
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
        }
        integrations = Start<IntegrationsApiMarker>(settings =>
        {
            settings["ConnectionStrings:IntegrationsDatabase"] = postgres.GetConnectionString();
            settings["DataProtection:KeysPath"] = Path.Combine(directory, "integrations-dp");
            settings["AgentRuntimes:AllowedHosts:0"] = OpenClawRecoveryWssFixture.DnsName;
            settings["InternalGrpc:ApiKey"] = bridge.WorkerKey;
        }, services =>
        {
            services.AddSingleton(bridge);
            services.AddSingleton(wss);
            services.AddScoped<ScopedInternalStartBridge>();
            services.AddGrpc(options => options.Interceptors.Add<ScopedInternalStartBridge>());
            services.Replace(ServiceDescriptor.Scoped<IOpenClawSessionFactory>(p => wss.ClientFactory(p.GetRequiredService<AgentRuntimeEndpointPolicy>())));
            services.Replace(ServiceDescriptor.Scoped<IOpenClawExecutionStore>(p =>
                new AcceptancePersistenceFault(new OpenClawExecutionStore(p.GetRequiredService<IServiceScopeFactory>()), bridge)));
        });
        var controlPlane = Start<ControlPlaneApiMarker>(settings =>
        {
            settings["ConnectionStrings:ControlPlaneDatabase"] = postgres.GetConnectionString();
            settings["IntegrationsGrpc:Address"] = integrations.Grpc;
        });
        var orchestrator = Start<OrchestratorApiMarker>(settings =>
        {
            settings["ConnectionStrings:OrchestratorDatabase"] = postgres.GetConnectionString();
            settings["ControlPlane:GrpcAddress"] = controlPlane.Grpc;
            settings["IntegrationsGrpc:Address"] = integrations.Grpc;
        });
        worker = Start<WorkerServiceMarker>(settings =>
        {
            settings["OrchestratorGrpc:Address"] = orchestrator.Grpc;
            settings["OrchestratorGrpc:ApiKey"] = bridge.WorkerKey;
            // Make the fixture RPC budget strictly larger than the production store's own 5 s
            // bound, so its typed storage-timeout response is observable without a deadline tie.
            // This changes only this test host, not production timeouts or cancellation handling.
            settings["OrchestratorGrpc:DeadlineSeconds"] = "15";
            settings["IntegrationsGrpc:Address"] = integrations.Grpc;
            settings["IntegrationsGrpc:ApiKey"] = bridge.WorkerKey;
            settings["IntegrationsGrpc:DeadlineSeconds"] = "120";
        });
        trace.Attach(worker.Factory.Services.GetRequiredService<IBus>());
        var identity = Start<IdentityApiMarker>(settings =>
        {
            settings["ConnectionStrings:IdentityDatabase"] = postgres.GetConnectionString();
            settings["JwtSigning:PrivateKeyPath"] = Path.Combine(directory, "private.pem");
            settings["DataProtection:KeysPath"] = Path.Combine(directory, "identity-dp");
            settings["IdentityBootstrap:Email"] = Email;
            settings["IdentityBootstrap:TemporaryPassword"] = InitialPassword;
            settings["IdentityBootstrap:DisplayName"] = "Synthetic OpenClaw Recovery Admin";
        });
        gateway = Start<GatewayMarker>(settings =>
        {
            foreach (var (cluster, host) in new[] { ("identity", identity.Http), ("control-plane", controlPlane.Http),
                ("orchestrator", orchestrator.Http), ("integrations", integrations.Http) })
                settings[$"ReverseProxy:Clusters:{cluster}:Destinations:primary:Address"] = host;
            settings["RabbitMq:Enabled"] = "true";
        });
        client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new Uri(gateway.Http), Timeout = TimeSpan.FromSeconds(30) };
        using (var anonymous = await client.GetAsync("/api/orchestrator/v1/runs")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await Login(InitialPassword);
        using (var changed = await client.PostAsJsonAsync("/api/identity/v1/users/me/change-password", new
        { currentPassword = InitialPassword, newPassword = Password })) AssertStatus(changed, HttpStatusCode.NoContent);
        await Login(Password);
        var me = (await client.GetFromJsonAsync<JsonElement>("/api/identity/v1/users/me", Json));
        bridge.Owner = me.GetProperty("id").GetGuid();
        connection = await Post<AgentRuntimeConnectionDto>("/api/integrations/v1/agent-runtimes", new
        {
            runtimeType = "OpenClaw",
            displayName = "Scoped internal recovery fixture",
            endpoint = wss.Endpoint,
            configurationJson = wss.Configuration,
        }, HttpStatusCode.Created);
        bridge.Connection = connection.Id;
        await AssertProductionGateClosed();
        await using var scope = integrations.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OpenClawCredentialStore>().ImportPairedAsync(bridge.Owner, bridge.Connection, 1, wss.Material, default);
        var direction = await Post<JsonElement>("/api/control-plane/v1/directions", new
        { name = "Recovery fixture", code = "recovery-fixture", status = "Active", sortOrder = 1 }, HttpStatusCode.Created);
        var definition = new
        {
            directionId = direction.GetProperty("id").GetGuid(),
            name = "Internal OpenClaw recovery",
            code = "internal-oc-recovery",
            status = "Active",
            executionType = "Ai",
            systemPrompt = FixtureSystemPrompt,
            systemInstructionMode = "AdditionalSystemInstructions",
            modelRoutesJson = "[]",
            toolPolicyJson = "[]",
            maxInputTokens = 100,
            maxOutputTokens = 100,
            maxEstimatedCostUsd = 1,
            maxAttempts = 1,
            runtimeType = "OpenClaw",
            runtimeConnectionId = bridge.Connection,
        };
        using (var blocked = await client.PostAsJsonAsync("/api/control-plane/v1/agents", definition)) AssertStatus(blocked, HttpStatusCode.BadRequest);
        Assert.Equal(0, wss.Agents);
        bridge.Enabled = true; // Single synthetic pair, interceptor lives ONLY in this test host.
        var agent = await Post<JsonElement>("/api/control-plane/v1/agents", definition, HttpStatusCode.Created);
        agentId = agent.GetProperty("id").GetGuid();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GatewayRunRecoversLostGrpcAcceptanceOverWssWithoutSecondAgentAndRetainsTerminalHistory(bool restartApplicationGateway)
    {
        var run = await CreateRun();
        var checkpoint = await bridge.Checkpoint.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("Accepted", checkpoint.Status);
        Assert.Equal(wss.UpstreamId, checkpoint.UpstreamId);
        var before = await Run(run.Id);
        var pending = await External(run.Id);
        Assert.Equal(AgentRunStatus.Running, before.Status);
        Assert.Equal(RunStepStatus.Running, Assert.Single(before.Steps).Status);
        Assert.Equal(ExternalExecutionStatus.Dispatching, pending.Status);
        Assert.Null(pending.ExternalExecutionId);
        Assert.Equal(checkpoint.ExecutionId, pending.Id);
        Assert.Equal("agent:main:aicc-" + pending.Id.ToString("N"), wss.SessionKey);
        Assert.Equal(pending.IdempotencyKey, wss.IdempotencyKey);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(before.Input))), wss.InputHash);
        Assert.Equal(1, wss.Agents);
        Assert.Equal(0, wss.Waits);
        if (restartApplicationGateway)
        {
            // This is AiControlCenter's stateless HTTP Gateway, NOT the OpenClaw runtime.
            var fresh = gateway.Factory.WithWebHostBuilder(_ => { });
            fresh.UseKestrel(new Uri(gateway.Http).Port);
            await gateway.Factory.DisposeAsync();
            hosts.Add(fresh);
            using (var started = fresh.CreateClient()) { }
            gateway = gateway with { Factory = fresh };
            Assert.Equal(before.Id, (await Run(run.Id)).Id); // Same JWT/session and persisted history.
        }
        bridge.DropReply.TrySetResult();
        var recovered = await bridge.Read.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("Submitted", recovered.State);
        Assert.Equal(wss.UpstreamId, recovered.ExternalExecutionId);
        await wss.FirstWait.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var accepted = await External(run.Id);
        Assert.Equal(wss.UpstreamId, accepted.ExternalExecutionId); // Commit BEFORE first agent.wait response.
        Assert.Equal(ExternalExecutionStatus.Submitted, accepted.Status);
        wss.ReleaseTimeout.TrySetResult();
        await wss.SecondWait.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(AgentRunStatus.Running, (await Run(run.Id)).Status);
        Assert.Equal(ExternalExecutionStatus.Submitted, (await External(run.Id)).Status); // Nonterminal timeout.
        wss.ReleaseTerminal.TrySetResult();
        await trace.WaitCompleted(1);
        var succeeded = await Run(run.Id);
        var external = await External(run.Id);
        Assert.Equal(AgentRunStatus.Succeeded, succeeded.Status);
        Assert.Equal(RunStepStatus.Succeeded, Assert.Single(succeeded.Steps).Status);
        Assert.NotNull(Assert.Single(succeeded.Steps).CompletedAt);
        Assert.Equal(ExternalExecutionStatus.Succeeded, external.Status);
        Assert.Equal(OpenClawRecoveryWssFixture.Output, succeeded.Result);
        Assert.Equal(succeeded.Result, external.Result);
        Assert.Equal(wss.UpstreamId, external.ExternalExecutionId);
        var binding = await Binding();
        Assert.Equal("Terminal", binding.Status);
        Assert.Equal(wss.UpstreamId, binding.UpstreamRunId);
        Assert.Equal(wss.TurnId, binding.ReceiptTurnId);
        Assert.NotEqual(binding.UpstreamRunId, binding.ReceiptTurnId);
        Assert.Equal(succeeded.Result, JsonSerializer.Deserialize<AgentRuntimeStatusResult>(binding.ResultJson!)!.Output);
        Assert.Equal(1, bridge.Starts);
        Assert.Equal(1, bridge.Reads);
        Assert.Equal(2, bridge.Observations);
        Assert.Equal(RecoveredCalls, bridge.Calls.ToArray());
        Assert.Equal(1, wss.Agents);
        Assert.Equal(2, wss.Waits);
        Assert.All(wss.WaitedRunIds, id => Assert.Equal(wss.UpstreamId, id));
        Assert.All(wss.WaitConnections, id => Assert.NotEqual(wss.AgentConnection, id));
        Assert.Equal(run.Id, trace.FirstJob!.RunId);
        await AssertTerminalReplay(run.Id, succeeded, external, binding);
        output.WriteLine($"PASS Gateway/real RabbitMQ/Worker/gRPC/WSS double: Run={run.Id}; ExternalExecution={external.Id}; upstream={wss.UpstreamId}; Succeeded; Start=1, agent=1, wait=2; completed logical republish upstream 1 -> 1; application Gateway restarted={restartApplicationGateway}.");
    }

    [Theory]
    [InlineData("missing", "openclaw_binding_not_found")]
    [InlineData("unknown", "openclaw_outcome_unknown")]
    [InlineData("unavailable", "openclaw_recovery_store_unavailable")]
    public async Task GatewayRunWithUnprovableHistoryFailsClosedWithoutRedispatch(string mode, string code)
    {
        bridge.Mode = mode;
        var run = await CreateRun();
        var checkpoint = await bridge.Checkpoint.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(mode == "missing" ? "Missing" : mode == "unknown" ? "OutcomeUnknown" : "Accepted", checkpoint.Status);
        await using var lockConnection = new NpgsqlConnection(postgres.GetConnectionString());
        NpgsqlTransaction? transaction = null;
        if (mode == "unavailable")
        {
            await lockConnection.OpenAsync();
            transaction = await lockConnection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("LOCK TABLE integrations.openclaw_execution_bindings IN ACCESS EXCLUSIVE MODE", lockConnection, transaction);
            await command.ExecuteNonQueryAsync(); // Barrier: lock held BEFORE RPC response loss/recovery.
        }
        try
        {
            bridge.DropReply.TrySetResult();
            var read = await bridge.Read.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("Ambiguous", read.State);
            Assert.Equal("OutcomeUnknown", read.DispatchEvidence);
            Assert.Equal(code, read.SafeErrorCode);
            Assert.Empty(read.ExternalExecutionId);
            Assert.Empty(read.Output);
            if (transaction is not null) { await transaction.RollbackAsync(); await transaction.DisposeAsync(); transaction = null; }
            await trace.WaitCompleted(1);
            var failed = await Run(run.Id);
            var external = await External(run.Id);
            Assert.Equal(AgentRunStatus.Failed, failed.Status);
            Assert.Equal(RunStepStatus.Failed, Assert.Single(failed.Steps).Status);
            Assert.Equal(ExternalExecutionStatus.Ambiguous, external.Status);
            Assert.Equal(ExternalDispatchState.OutcomeUnknown, external.DispatchState);
            Assert.Equal(code, external.SafeErrorCode);
            Assert.Null(external.ExternalExecutionId);
            Assert.Null(failed.Result);
            Assert.Equal(1, bridge.Starts);
            Assert.Equal(1, bridge.Reads);
            Assert.Equal(0, bridge.Observations);
            Assert.Equal(UnknownCalls, bridge.Calls.ToArray());
            Assert.Equal(mode == "missing" ? 0 : 1, wss.Agents);
            Assert.Equal(0, wss.Waits);
            Assert.Equal(run.Id, trace.FirstJob!.RunId);
            await AssertTerminalReplay(run.Id, failed, external, mode == "missing" ? null : await Binding());
            output.WriteLine($"PASS unknown history={mode}; Run={run.Id}; ExternalExecution={external.Id}; safe code={code}; Ambiguous/OutcomeUnknown; terminal Run/Step Failed; Start calls=1, no repeat agent, observations=0. Temporary store outage used a held PostgreSQL table lock, then released it.");
        }
        finally { if (transaction is not null) { await transaction.RollbackAsync(); await transaction.DisposeAsync(); } }
    }

    private async Task AssertTerminalReplay(Guid runId, AgentRunDto run, ExternalExecutionDto external, OpenClawExecutionBinding? binding)
    {
        bridge.Enabled = false; // Even the test-only NEW dispatch bridge is closed on terminal replay.
        var counts = (bridge.Starts, bridge.Reads, bridge.Observations, wss.Connections, wss.Agents, wss.Waits);
        var sender = worker.Factory.Services.GetRequiredService<IBus>();
        var endpoint = await sender.GetSendEndpoint(new Uri("queue:" + Queue));
        var envelope = NewId.NextGuid();
        await endpoint.Send(trace.FirstJob!, context => context.MessageId = envelope);
        var repeat = await trace.WaitCompleted(2);
        Assert.Equal(envelope, repeat.Envelope);
        Assert.Equal(trace.FirstJob, repeat.Job);
        Assert.False(repeat.Redelivered); // Logical re-publication with a fresh envelope, NOT AMQP nack/requeue.
        Assert.Equal(JsonSerializer.Serialize(run, Json), JsonSerializer.Serialize(await Run(runId), Json));
        Assert.Equal(external, await External(runId));
        Assert.Equal(counts, (bridge.Starts, bridge.Reads, bridge.Observations, wss.Connections, wss.Agents, wss.Waits));
        if (binding is not null) Assert.Equal(JsonSerializer.Serialize(binding), JsonSerializer.Serialize(await Binding()));
        await using var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
        Assert.Equal(1, await db.AgentRuns.CountAsync());
        Assert.Equal(1, await db.RunSteps.CountAsync());
        Assert.Equal(1, await db.ExternalExecutions.CountAsync());
        Assert.Equal(0, await db.AiProviderAttempts.CountAsync());
        await using var integrationDb = new IntegrationsDbContext(Options<IntegrationsDbContext>("integrations"));
        Assert.Equal(binding is null ? 0 : 1, await integrationDb.Set<OpenClawExecutionBinding>().CountAsync());
        await AssertProductionGateClosed();
        Assert.False(wss.ProtocolFailure.Task.IsCompleted, "WSS fixture protocol/authentication assertion failed; raw frames suppressed.");
    }

    private async Task AssertProductionGateClosed()
    {
        var dto = Assert.Single((await client.GetFromJsonAsync<AgentRuntimeConnectionDto[]>("/api/integrations/v1/agent-runtimes", Json))!);
        // Connection health is separate from execution approval. Creation cannot check a
        // Gateway before paired credentials exist, so health is Degraded/NotChecked.
        Assert.Equal(AgentRuntimeConnectionStatus.Degraded, dto.Status);
        Assert.Equal("NotChecked", Assert.IsType<OpenClawGatewayAvailability>(dto.GatewayAvailability).State);
        Assert.False(dto.Capabilities.VerifiedContract);
        Assert.False(dto.Capabilities.SupportsStart);
        Assert.False(integrations.Factory.Services.GetRequiredService<IOptions<OpenClawExecutionOptions>>().Value.Enabled);
        using var channel = GrpcChannel.ForAddress(integrations.Grpc);
        var service = new AgentRuntimeExecution.AgentRuntimeExecutionClient(channel);
        var key = new Metadata { { "x-worker-api-key", bridge.WorkerKey } };
        var result = await service.ValidateConnectionAsync(new() { OwnerUserId = bridge.Owner.ToString(), RuntimeConnectionId = bridge.Connection.ToString(), RuntimeType = "OpenClaw" }, key);
        Assert.False(result.Available);
        var denied = await Assert.ThrowsAsync<RpcException>(() => service.StartAsync(new()
        {
            OwnerUserId = bridge.Owner.ToString(),
            RuntimeConnectionId = bridge.Connection.ToString(),
            RuntimeType = "OpenClaw",
            RunId = Guid.NewGuid().ToString(),
            ExecutionId = Guid.NewGuid().ToString(),
            StepSequence = 1,
            IdempotencyKey = "closed-gate-probe",
            DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"),
            Input = "synthetic gate probe",
        }, key).ResponseAsync);
        Assert.Equal(StatusCode.FailedPrecondition, denied.StatusCode);
    }

    private async Task<AgentRunDto> CreateRun() => await Post<AgentRunDto>("/api/orchestrator/v1/runs", new
    { agentId, input = "deterministic WSS recovery fixture input" }, HttpStatusCode.Accepted);
    private async Task<AgentRunDto> Run(Guid id) => (await client.GetFromJsonAsync<AgentRunDto>($"/api/orchestrator/v1/runs/{id}", Json))!;
    private async Task<ExternalExecutionDto> External(Guid id) => Assert.Single((await client.GetFromJsonAsync<ExternalExecutionDto[]>(
        $"/api/orchestrator/v1/runs/{id}/external-executions", Json))!);
    private async Task<OpenClawExecutionBinding> Binding()
    {
        await using var db = new IntegrationsDbContext(Options<IntegrationsDbContext>("integrations"));
        return await db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync();
    }
    private async Task Login(string password)
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("/api/identity/v1/auth/login", new { email = Email, password });
        AssertStatus(response, HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.GetProperty("accessToken").GetString());
    }
    private async Task<T> Post<T>(string path, object body, HttpStatusCode expected)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        AssertStatus(response, expected);
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }
    private static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected) => Assert.True(response.StatusCode == expected,
        $"Expected HTTP {(int)expected}, got {(int)response.StatusCode}; body suppressed.");
    private DbContextOptions<T> Options<T>(string schema) where T : DbContext => new DbContextOptionsBuilder<T>()
        .UseNpgsql(postgres.GetConnectionString(), o => o.MigrationsHistoryTable("__EFMigrationsHistory", schema)).Options;
    private Host<T> Start<T>(Action<Dictionary<string, string?>> configure, Action<IServiceCollection>? customize = null) where T : class
    {
        var http = FreePort(); var grpc = FreePort();
        var rabbitCredentials = new Uri(rabbit.GetConnectionString()).UserInfo.Split(':', 2);
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:PublicKeyPath"] = Path.Combine(directory, "public.pem"),
            ["Kestrel:Endpoints:Http:Url"] = $"http://127.0.0.1:{http}",
            ["Kestrel:Endpoints:Http:Protocols"] = "Http1",
            ["Kestrel:Endpoints:Grpc:Url"] = $"http://127.0.0.1:{grpc}",
            ["Kestrel:Endpoints:Grpc:Protocols"] = "Http2",
            ["WorkerGrpc:ApiKey"] = bridge.WorkerKey,
            ["RabbitMq:Host"] = rabbit.Hostname,
            ["RabbitMq:Port"] = rabbit.GetMappedPublicPort(5672).ToString(CultureInfo.InvariantCulture),
            ["RabbitMq:Username"] = Uri.UnescapeDataString(rabbitCredentials[0]),
            ["RabbitMq:Password"] = Uri.UnescapeDataString(rabbitCredentials[1]),
            ["Providers:GitHub:Enabled"] = "false",
            ["Providers:LocalCopilotCli:Enabled"] = "false",
        };
        configure(settings);
        var factory = new WebApplicationFactory<T>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development").ConfigureLogging(logging => logging.ClearProviders());
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            builder.ConfigureServices(services =>
            {
                services.Configure<MassTransitHostOptions>(o => o.WaitUntilStarted = true);
                customize?.Invoke(services);
            });
        });
        factory.UseKestrel(http); hosts.Add(factory);
        using (var started = factory.CreateClient()) { }
        return new(factory, $"http://127.0.0.1:{http}/", $"http://127.0.0.1:{grpc}");
    }
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        bridge.DropReply.TrySetResult(); wss.ReleaseTimeout.TrySetResult(); wss.ReleaseTerminal.TrySetResult();
        client?.Dispose();
        foreach (var host in Enumerable.Reverse(hosts)) await host.DisposeAsync();
        trace.Dispose(); await wss.DisposeAsync(); await rabbit.DisposeAsync(); await postgres.DisposeAsync();
        // Synthetic key material stays in the OS temp directory, never in the repository.
    }
    private sealed record Host<T>(WebApplicationFactory<T> Factory, string Http, string Grpc) where T : class;
    private sealed record DispatchCheckpoint(Guid ExecutionId, string Status, string? UpstreamId);
    private sealed class BridgeState
    {
        internal readonly string WorkerKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        internal Guid Owner, Connection;
        internal volatile bool Enabled;
        internal string Mode = "accepted";
        internal int Starts, Reads, Observations;
        internal ConcurrentQueue<string> Calls { get; } = new();
        internal TaskCompletionSource<DispatchCheckpoint> Checkpoint { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DropReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<AgentRuntimeExecutionReply> Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    // Test-only seam. Nothing references this from src or from deployment configuration.
    private sealed class ScopedInternalStartBridge(BridgeState state, IServiceScopeFactory scopes, OpenClawInternalRuntime runtime,
        OpenClawRecoveryWssFixture wss) : Interceptor
    {
        public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context,
            UnaryServerMethod<TRequest, TResponse> continuation)
        {
            if (request is StartAgentRuntimeRequest tracked && tracked.OperationId.StartsWith("runtime:", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref state.Starts); // Count attempted Start even when the bridge/gate is closed.
                state.Calls.Enqueue("Start");
            }
            if (request is ReadPersistedAgentRuntimeExecutionRequest)
            {
                Interlocked.Increment(ref state.Reads);
                state.Calls.Enqueue("ReadPersistedExecution");
                var before = wss.Connections;
                var reply = await continuation(request, context); // REAL authenticated storage-only RPC.
                Assert.Equal(before, wss.Connections);
                state.Read.TrySetResult((AgentRuntimeExecutionReply)(object)reply!);
                return reply;
            }
            if (request is GetAgentRuntimeStatusRequest) { Interlocked.Increment(ref state.Observations); state.Calls.Enqueue("GetStatus"); }
            var identity = request switch
            {
                StartAgentRuntimeRequest start => (start.OwnerUserId, start.RuntimeConnectionId, start.RuntimeType),
                ValidateAgentRuntimeConnectionRequest validate => (validate.OwnerUserId, validate.RuntimeConnectionId, validate.RuntimeType),
                _ => default,
            };
            if (!state.Enabled || identity != (state.Owner.ToString(), state.Connection.ToString(), "OpenClaw"))
                return await continuation(request, context);
            var supplied = Encoding.UTF8.GetBytes(context.RequestHeaders.GetValue("x-worker-api-key") ?? string.Empty);
            if (!CryptographicOperations.FixedTimeEquals(supplied, Encoding.UTF8.GetBytes(state.WorkerKey)))
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Internal fixture authentication failed."));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            Assert.True(await db.AgentRuntimeConnections.AnyAsync(c => c.Id == state.Connection && c.OwnerUserId == state.Owner
                && c.RuntimeType == AgentRuntimeKind.OpenClaw && c.Status == AgentRuntimeConnectionStatus.Degraded));
            if (request is ValidateAgentRuntimeConnectionRequest)
                return (TResponse)(object)new ValidateAgentRuntimeConnectionReply { Available = true, Code = "ScopedInternalTestOnly" };
            var startRequest = (StartAgentRuntimeRequest)(object)request;
            Assert.Equal(1, Volatile.Read(ref state.Starts));
            Assert.Equal(FixtureSystemPrompt, startRequest.SystemPrompt);
            var executionId = Guid.Parse(startRequest.ExecutionId);
            if (state.Mode == "missing") state.Checkpoint.TrySetResult(new(executionId, "Missing", null));
            else
            {
                // Known internal foundation request shape: null SystemPrompt. This is an explicit
                // fixture projection, NOT evidence that production supports/drops system overrides.
                var result = await runtime.StartAsync(state.Connection, new(state.Owner, Guid.Parse(startRequest.RunId), startRequest.StepSequence,
                    startRequest.OperationId, startRequest.CorrelationId, startRequest.IdempotencyKey, startRequest.Input, null,
                    DateTimeOffset.Parse(startRequest.DeadlineAt, CultureInfo.InvariantCulture), null, null, executionId), context.CancellationToken);
                var expected = state.Mode == "unknown" ? AgentRuntimeExecutionState.Ambiguous : AgentRuntimeExecutionState.Submitted;
                if (result.State != expected)
                {
                    state.Checkpoint.TrySetException(new InvalidOperationException(
                        $"Internal WSS fixture Start failed before checkpoint: {result.State} / {result.SafeErrorCode}; client category={wss.ClientFailureCategory}; connections={wss.Connections}; server category={(wss.ProtocolFailure.Task.IsCompletedSuccessfully ? wss.ProtocolFailure.Task.Result.GetType().Name : "none")}; raw details suppressed."));
                    throw new RpcException(new Status(StatusCode.Unavailable, "Internal fixture failed before checkpoint."));
                }
                await using var confirmation = scopes.CreateAsyncScope();
                var binding = await confirmation.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                    .Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync(x => x.OwnerUserId == state.Owner
                        && x.RuntimeConnectionId == state.Connection && x.ExecutionId == executionId);
                Assert.Equal(state.Mode == "unknown" ? "OutcomeUnknown" : "Accepted", binding.Status);
                Assert.Equal(state.Mode == "unknown" ? AgentRuntimeExecutionState.Ambiguous : AgentRuntimeExecutionState.Submitted, result.State);
                state.Checkpoint.TrySetResult(new(executionId, binding.Status, binding.UpstreamRunId));
            }
            await state.DropReply.Task.WaitAsync(context.CancellationToken);
            context.GetHttpContext().Abort(); // Accepted response is genuinely not delivered over HTTP/2.
            throw new RpcException(new Status(StatusCode.Unavailable, "Synthetic response lost after dispatch checkpoint."));
        }
    }
    private sealed class AcceptancePersistenceFault(IOpenClawExecutionStore actual, BridgeState state) : IOpenClawExecutionStore
    {
        public Task<OpenClawExecutionBinding?> FindAsync(Guid o, Guid c, Guid e, string key, CancellationToken ct) => actual.FindAsync(o, c, e, key, ct);
        public Task<bool> ClaimAsync(OpenClawExecutionBinding b, CancellationToken ct) => actual.ClaimAsync(b, ct);
        public Task AcceptAsync(OpenClawExecutionBinding b, string id, CancellationToken ct) => state.Mode == "unknown"
            ? throw new OpenClawTransportException("openclaw_acceptance_not_persisted") : actual.AcceptAsync(b, id, ct);
        public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding b, OpenClawObservation o, CancellationToken ct) => actual.CompleteAsync(b, o, ct);
    }
    private sealed record Delivery(ExecuteAiAgentRunV1 Job, Guid? Envelope, bool Redelivered);
    private sealed class WorkerTrace : IConsumeObserver, IReceiveObserver, IDisposable
    {
        private readonly ConcurrentQueue<Delivery> completed = new();
        private readonly SemaphoreSlim available = new(0);
        private ConnectHandle? consume, receive;
        internal ExecuteAiAgentRunV1? FirstJob;
        internal void Attach(IBus bus) { consume = bus.ConnectConsumeObserver(this); receive = bus.ConnectReceiveObserver(this); }
        public Task PreConsume<T>(ConsumeContext<T> context) where T : class
        {
            if (context.Message is ExecuteAiAgentRunV1 job)
                Interlocked.CompareExchange(ref FirstJob, job, null);
            return Task.CompletedTask;
        }
        public Task PostConsume<T>(ConsumeContext<T> context) where T : class => Task.CompletedTask;
        public Task ConsumeFault<T>(ConsumeContext<T> context, Exception error) where T : class => Task.CompletedTask;
        public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostReceive(ReceiveContext context) => Task.CompletedTask;
        public Task ReceiveFault(ReceiveContext context, Exception error) => Task.CompletedTask;
        public Task PostConsume<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType) where T : class
        {
            if (context.Message is ExecuteAiAgentRunV1 job && consumerType.EndsWith(nameof(AiAgentRunConsumer), StringComparison.Ordinal))
            { completed.Enqueue(new(job, context.MessageId, context.ReceiveContext.Redelivered)); available.Release(); }
            return Task.CompletedTask;
        }
        public Task ConsumeFault<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType, Exception error) where T : class
        {
            return Task.CompletedTask;
        }
        internal async Task<Delivery> WaitCompleted(int count)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (completed.Count < count) await available.WaitAsync(deadline.Token);
            return completed.ToArray()[count - 1];
        }
        public void Dispose() { consume?.Disconnect(); receive?.Disconnect(); available.Dispose(); }
    }
}
