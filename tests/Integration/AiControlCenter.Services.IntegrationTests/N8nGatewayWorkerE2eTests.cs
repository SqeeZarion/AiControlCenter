using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiControlCenter.Contracts.V1;
using AiControlCenter.ControlPlane.Api;
using AiControlCenter.ControlPlane.Infrastructure.Persistence;
using AiControlCenter.Gateway;
using AiControlCenter.Identity.Api;
using AiControlCenter.Identity.Infrastructure.Persistence;
using AiControlCenter.Integrations.Api;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Orchestrator.Api;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using AiControlCenter.Worker.Service;
using AiControlCenter.Worker.Service.Messaging;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit.Abstractions;

namespace AiControlCenter.Services.IntegrationTests;

// Production application entry points on real TCP Kestrel, real RabbitMQ and migrated PostgreSQL.
// Only the exact fixture connection's capability gate and test DNS mapping are decorated below.
public sealed class N8nGatewayWorkerE2eTests : IAsyncLifetime, IAsyncDisposable
{
    private const string AdmissionMigration = "20261119224454_AddN8nDispatchAdmissions";
    private const string PreviousMigration = "20261112125253_AddAgentRuntimeConnections";
    private const string WorkflowId = "AiCCN8nWebhookV1";
    private const string N8nHost = "n8n-e2e";
    private const string WorkerQueue = "aicontrolcenter-worker-agent-runs-v1";
    private const string Email = "n8n-e2e@example.test";
    private const string BootstrapPassword = "Synthetic-Bootstrap-Password-123!";
    private const string ChangedPassword = "Synthetic-Changed-Password-456!";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly ITestOutputHelper output;
    private readonly INetwork network = new NetworkBuilder().WithName("aicc-n8n-e2e-" + Guid.NewGuid().ToString("N")).Build();
    private readonly PostgreSqlContainer postgres;
    private readonly RabbitMqContainer rabbit;
    private readonly IContainer n8n;
    private readonly string signingSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    private readonly string workerKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    private readonly string rabbitPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private readonly string temporaryDirectory = Path.Combine(Path.GetTempPath(), "aicc-n8n-e2e-" + Guid.NewGuid().ToString("N"));
    private readonly FixturePermission permission = new();
    private readonly WorkerEvidence workerEvidence = new();
    private readonly ConcurrentQueue<Exception> consumeFaults = new();
    private readonly List<IAsyncDisposable> hosts = [];
    private ServiceProvider? migrationServices;
    private Host<IntegrationsApiMarker>? integrations;
    private Host<OrchestratorApiMarker>? orchestrator;
    private Host<WorkerServiceMarker>? worker;
    private HttpClient? client;

    public N8nGatewayWorkerE2eTests(ITestOutputHelper output)
    {
        this.output = output;
        postgres = new PostgreSqlBuilder("postgres:17.5-alpine")
            .WithNetwork(network).WithNetworkAliases("postgres-e2e").Build();
        rabbit = new RabbitMqBuilder("rabbitmq:4.1.4-management-alpine")
            .WithNetwork(network).WithNetworkAliases("rabbit-e2e")
            .WithUsername("n8n_e2e").WithPassword(rabbitPassword).Build();
        n8n = new ContainerBuilder(
                "docker.n8n.io/n8nio/n8n:2.47.5@sha256:e29e9cc965a16d07d989f115f729f8a1c7aff58688d4850247fa495d4d7aae2f")
            .WithNetwork(network).WithNetworkAliases(N8nHost)
            .WithPortBinding(5678, true)
            .WithCreateParameterModifier(parameters =>
            {
                foreach (var binding in parameters.HostConfig!.PortBindings!["5678/tcp"])
                    binding.HostIP = "127.0.0.1";
            })
            .WithEnvironment("N8N_ENCRYPTION_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))
            .WithEnvironment("N8N_DIAGNOSTICS_ENABLED", "false")
            .WithEnvironment("N8N_VERSION_NOTIFICATIONS_ENABLED", "false")
            .WithEnvironment("N8N_SECURE_COOKIE", "false")
            .WithEnvironment("N8N_RUNNERS_ENABLED", "true")
            .WithEnvironment("N8N_RUNNERS_MODE", "internal")
            .WithEnvironment("N8N_INSTANCE_OWNER_MANAGED_BY_ENV", "true")
            .WithEnvironment("N8N_INSTANCE_OWNER_EMAIL", "fixture@localhost.invalid")
            .WithEnvironment("N8N_INSTANCE_OWNER_FIRST_NAME", "Isolated")
            .WithEnvironment("N8N_INSTANCE_OWNER_LAST_NAME", "Fixture")
            // Public synthetic fixture hash; no real account or host configuration.
            .WithEnvironment("N8N_INSTANCE_OWNER_PASSWORD_HASH", "$2b$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy")
            .WithResourceMapping(File.ReadAllBytes(Path.Combine(RepositoryRoot(),
                "docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json")), "/tmp/workflow.json")
            .WithResourceMapping(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { id = "AiCCN8nJwtV1", name = "AiControlCenter runtime webhook JWT v1", type = "jwtAuth",
                    data = new { keyType = "passphrase", secret = signingSecret, algorithm = "HS256" } },
            }), "/tmp/credentials.json")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request =>
                request.ForPort(5678).ForPath("healthz/readiness")))
            .Build();
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(temporaryDirectory);
        using (var rsa = RSA.Create(2048))
        {
            File.WriteAllText(PublicKeyPath, rsa.ExportSubjectPublicKeyInfoPem());
            File.WriteAllText(PrivateKeyPath, rsa.ExportPkcs8PrivateKeyPem());
        }
        await network.CreateAsync();
        await Task.WhenAll(postgres.StartAsync(), rabbit.StartAsync(), n8n.StartAsync());
        await N8nCommandAsync("import:credentials", "--input=/tmp/credentials.json");
        await N8nCommandAsync("import:workflow", "--input=/tmp/workflow.json");
        await N8nCommandAsync("publish:workflow", "--id=" + WorkflowId);
        await n8n.StopAsync();
        await n8n.StartAsync();

        // Upgrade the actual previous schema with EF's migrator, never EnsureCreated.
        migrationServices = N8nDurableAdmissionTests.Services(postgres.GetConnectionString());
        await using (var scope = migrationServices.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigration);
            var previous = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
            Assert.Equal(PreviousMigration, previous.Last());
            Assert.False(await AdmissionTableExistsAsync());
            await migrator.MigrateAsync();
            var upgraded = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
            Assert.Equal(previous.Append(AdmissionMigration), upgraded);
            Assert.True(await AdmissionTableExistsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            output.WriteLine($"EF upgrade: {PreviousMigration} -> {AdmissionMigration}; table absent -> present; history +1; pending model changes=0.");
        }
        await using (var db = new IdentityDbContext(Options<IdentityDbContext>("identity")))
            await db.Database.MigrateAsync();
        await using (var db = new ControlPlaneDbContext(Options<ControlPlaneDbContext>("control_plane")))
            await db.Database.MigrateAsync();
        await using (var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator")))
            await db.Database.MigrateAsync();

        integrations = Start<IntegrationsApiMarker>(settings =>
        {
            settings["ConnectionStrings:IntegrationsDatabase"] = postgres.GetConnectionString();
            settings["DataProtection:KeysPath"] = Path.Combine(temporaryDirectory, "integrations-dp");
            settings["AgentRuntimes:AllowedHosts:0"] = N8nHost;
            settings["InternalGrpc:ApiKey"] = workerKey;
        }, services =>
        {
            // Test-only DNS bridge to the isolated container's random loopback port. Real HTTP,
            // unchanged request URI/JWT, no fake response/transport, redirects and proxy disabled.
            services.AddHttpClient("agent-runtime").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectCallback = async (context, token) =>
                {
                    if (context.DnsEndPoint.Host != N8nHost || context.DnsEndPoint.Port != 5678)
                        throw new InvalidOperationException("Unexpected fixture runtime destination.");
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(n8n.Hostname, n8n.GetMappedPublicPort(5678), token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                },
            });
            var descriptor = services.Single(item => item.ServiceType == typeof(IAgentRuntimeAdapter)
                && item.ImplementationType?.Name == "DurableN8nAgentRuntimeAdapter");
            services.Remove(descriptor);
            services.AddScoped<IAgentRuntimeAdapter>(provider => new FixtureAdapter(
                (IAgentRuntimeAdapter)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!), permission));
        });
        var controlPlane = Start<ControlPlaneApiMarker>(settings =>
        {
            settings["ConnectionStrings:ControlPlaneDatabase"] = postgres.GetConnectionString();
            settings["IntegrationsGrpc:Address"] = integrations.GrpcAddress;
        });
        orchestrator = Start<OrchestratorApiMarker>(settings =>
        {
            settings["ConnectionStrings:OrchestratorDatabase"] = postgres.GetConnectionString();
            settings["ControlPlane:GrpcAddress"] = controlPlane.GrpcAddress;
            settings["IntegrationsGrpc:Address"] = integrations.GrpcAddress;
        });
        worker = Start<WorkerServiceMarker>(settings =>
        {
            settings["OrchestratorGrpc:Address"] = orchestrator.GrpcAddress;
            settings["OrchestratorGrpc:ApiKey"] = workerKey;
            settings["IntegrationsGrpc:Address"] = integrations.GrpcAddress;
            settings["IntegrationsGrpc:ApiKey"] = workerKey;
            settings["IntegrationsGrpc:DeadlineSeconds"] = "60";
        });
        // Observer records PostConsume on the actual production consumer, not an extra probe consumer.
        workerEvidence.Attach(worker.Factory.Services.GetRequiredService<IBus>(), consumeFaults);
        var identity = Start<IdentityApiMarker>(settings =>
        {
            settings["ConnectionStrings:IdentityDatabase"] = postgres.GetConnectionString();
            settings["JwtSigning:PrivateKeyPath"] = PrivateKeyPath;
            settings["DataProtection:KeysPath"] = Path.Combine(temporaryDirectory, "identity-dp");
            settings["IdentityBootstrap:Email"] = Email;
            settings["IdentityBootstrap:TemporaryPassword"] = BootstrapPassword;
            settings["IdentityBootstrap:DisplayName"] = "Synthetic E2E Admin";
        });
        var gateway = Start<GatewayMarker>(settings =>
        {
            foreach (var (cluster, host) in new[]
            {
                ("identity", identity.HttpAddress), ("control-plane", controlPlane.HttpAddress),
                ("orchestrator", orchestrator.HttpAddress), ("integrations", integrations.HttpAddress),
            }) settings[$"ReverseProxy:Clusters:{cluster}:Destinations:primary:Address"] = host;
            settings["RabbitMq:Enabled"] = "true";
        });
        client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(gateway.HttpAddress),
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    [Fact]
    public async Task MigratedGatewayRunAndWorkerLogicalRedeliveryKeepOneJwtAuthenticatedN8nExecution()
    {
        using (var anonymous = await client!.GetAsync("/api/integrations/v1/agent-runtimes"))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await LoginAsync(BootstrapPassword);
        using (var changed = await client!.PostAsJsonAsync("/api/identity/v1/users/me/change-password", new
        { currentPassword = BootstrapPassword, newPassword = ChangedPassword }))
            AssertStatus(changed, HttpStatusCode.NoContent, "Identity password change");
        await LoginAsync(ChangedPassword);
        var me = await client!.GetFromJsonAsync<JsonElement>("/api/identity/v1/users/me", Json);
        var owner = me.GetProperty("id").GetGuid();

        var connection = await PostAsync<AgentRuntimeConnectionDto>("/api/integrations/v1/agent-runtimes", new
        {
            runtimeType = "N8n",
            displayName = "Synthetic deterministic n8n E2E",
            endpoint = "http://" + N8nHost + ":5678",
            secret = signingSecret,
            configurationJson = "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}",
        }, HttpStatusCode.Created);
        Assert.Equal(AgentRuntimeConnectionStatus.Experimental, connection.Status);
        Assert.True(connection.Capabilities.Experimental);
        Assert.False(connection.Capabilities.VerifiedContract);
        Assert.False(connection.Capabilities.SupportsIdempotency);
        var direction = await PostAsync<JsonElement>("/api/control-plane/v1/directions", new
        { name = "N8n E2E", code = "n8n-e2e", status = "Active", sortOrder = 1 }, HttpStatusCode.Created);
        var agentRequest = new
        {
            directionId = direction.GetProperty("id").GetGuid(),
            name = "N8n deterministic E2E",
            code = "n8n-e2e",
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
        };
        using (var blocked = await client.PostAsJsonAsync("/api/control-plane/v1/agents", agentRequest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
            var error = await blocked.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("RuntimeConnectionUnavailable", error.GetProperty("code").GetString());
        }
        Assert.Empty(await ExecutionsAsync());
        await using (var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator")))
            Assert.Empty(await db.AgentRuns.ToArrayAsync());
        output.WriteLine("Normal configuration: Experimental=true, Verified=false, SupportsIdempotency=false; Gateway agent mutation blocked; upstream all-status count=0, Runs=0.");

        // No production switch: this test assembly alone can permit this exact owner+connection.
        permission.Allow(owner, connection.Id);
        var validated = await PostAsync<AgentRuntimeConnectionDto>(
            $"/api/integrations/v1/agent-runtimes/{connection.Id}/validate", new { }, HttpStatusCode.OK);
        Assert.Equal(AgentRuntimeConnectionStatus.Healthy, validated.Status);
        var agent = await PostAsync<JsonElement>("/api/control-plane/v1/agents", agentRequest, HttpStatusCode.Created);
        var run = await PostAsync<AgentRunDto>("/api/orchestrator/v1/runs", new
        { agentId = agent.GetProperty("id").GetGuid(), input = "isolated deterministic n8n full-path echo" }, HttpStatusCode.Accepted);
        var first = await workerEvidence.WaitAsync(1);
        Assert.Equal(run.Id, first.Job.RunId);
        Assert.Equal(nameof(AiAgentRunConsumer), first.Consumer);
        Assert.False(first.Redelivered);
        var finished = await client.GetFromJsonAsync<AgentRunDto>($"/api/orchestrator/v1/runs/{run.Id}", Json);
        Assert.Equal(AgentRunStatus.Succeeded, finished!.Status);
        var step = Assert.Single(finished.Steps);
        Assert.Equal(RunStepStatus.Succeeded, step.Status);
        Assert.NotNull(step.CompletedAt);
        var external = Assert.Single((await client.GetFromJsonAsync<ExternalExecutionDto[]>(
            $"/api/orchestrator/v1/runs/{run.Id}/external-executions", Json))!);
        Assert.Equal(ExternalExecutionStatus.Succeeded, external.Status);
        Assert.Equal(ExternalDispatchState.TransportAccepted, external.DispatchState);
        Assert.NotNull(external.CompletedAt);
        Assert.Equal(finished.Result, external.Result);
        Assert.Equal(connection.Id, external.RuntimeConnectionId);
        Assert.Equal($"{run.Id:N}:runtime:1", external.IdempotencyKey);
        var before = Assert.Single(await ExecutionsAsync());
        Assert.Equal("success", before.Status);
        Assert.Equal(before.Id, external.ExternalExecutionId);
        Assert.Equal($"n8n deterministic execution {before.Id} completed", finished.Result);
        var admissionBefore = await AdmissionAsync(connection.Id);
        Assert.Equal("Completed", admissionBefore.Status);
        Assert.Equal(external.IdempotencyKey, admissionBefore.IdempotencyKey);
        var admissionResult = JsonSerializer.Deserialize<AgentRuntimeStartResult>(admissionBefore.ResultJson!);
        Assert.Equal(before.Id, admissionResult!.ExternalExecutionId);
        Assert.Equal(finished.Result, admissionResult.Output);

        // Logical task re-publication with a fresh transport envelope: broker/inbox MessageId dedup
        // cannot satisfy the assertion. Job MessageId, RunId, payload and all operation identities stay identical.
        var bus = worker!.Factory.Services.GetRequiredService<IBus>();
        var endpoint = await bus.GetSendEndpoint(new Uri("queue:" + WorkerQueue));
        var secondEnvelope = NewId.NextGuid();
        await endpoint.Send(first.Job, context => context.MessageId = secondEnvelope);
        var second = await workerEvidence.WaitAsync(2);
        Assert.Equal(nameof(AiAgentRunConsumer), second.Consumer);
        Assert.Equal(first.Job, second.Job);
        Assert.Equal(secondEnvelope, second.EnvelopeId);
        Assert.NotEqual(first.EnvelopeId, second.EnvelopeId);
        Assert.False(second.Redelivered); // Not an AMQP nack/requeue; real second consume of one logical job.
        Assert.True(consumeFaults.IsEmpty, "Worker consume fault; exception details suppressed.");
        Assert.Equal(before, Assert.Single(await ExecutionsAsync()));
        var admissionAfter = await AdmissionAsync(connection.Id);
        Assert.Equal(admissionBefore.ClaimToken, admissionAfter.ClaimToken);
        Assert.Equal(admissionBefore.RequestHash, admissionAfter.RequestHash);
        Assert.Equal(admissionBefore.ResultJson, admissionAfter.ResultJson);
        Assert.Equal(admissionBefore.CompletedAt, admissionAfter.CompletedAt);
        var after = await client.GetFromJsonAsync<AgentRunDto>($"/api/orchestrator/v1/runs/{run.Id}", Json);
        Assert.Equal(JsonSerializer.Serialize(finished, Json), JsonSerializer.Serialize(after, Json));
        var externalAfter = Assert.Single((await client.GetFromJsonAsync<ExternalExecutionDto[]>(
            $"/api/orchestrator/v1/runs/{run.Id}/external-executions", Json))!);
        Assert.Equal(external, externalAfter);
        await using (var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator")))
        {
            Assert.Equal(1, await db.AgentRuns.CountAsync());
            Assert.Equal(1, await db.RunSteps.CountAsync());
            Assert.Equal(1, await db.ExternalExecutions.CountAsync());
            Assert.Equal(0, await db.AiProviderAttempts.CountAsync());
        }
        Assert.Equal(2, workerEvidence.Count);
        output.WriteLine($"PASS Run={run.Id}; Step={step.Id}; ExternalExecution={external.Id}; n8n={before.Id}; all Succeeded; admission Completed; result matched.");
        output.WriteLine($"Worker PostConsume #1 envelope={first.EnvelopeId}; #2 envelope={second.EnvelopeId}; same logical MessageId={first.Job.MessageId}; consumer=AiAgentRunConsumer; completed twice; AMQP Redelivered=false (logical re-publication). n8n all-status executions 1 -> 1; one Run/Step/ExternalExecution; terminal result/revision unchanged.");
    }

    private Host<T> Start<T>(Action<Dictionary<string, string?>> configure, Action<IServiceCollection>? services = null) where T : class
    {
        var httpPort = FreePort();
        var grpcPort = FreePort();
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:PublicKeyPath"] = PublicKeyPath,
            ["Kestrel:Endpoints:Http:Url"] = $"http://127.0.0.1:{httpPort}",
            ["Kestrel:Endpoints:Http:Protocols"] = "Http1",
            ["Kestrel:Endpoints:Grpc:Url"] = $"http://127.0.0.1:{grpcPort}",
            ["Kestrel:Endpoints:Grpc:Protocols"] = "Http2",
            ["WorkerGrpc:ApiKey"] = workerKey,
            ["RabbitMq:Host"] = rabbit.Hostname,
            ["RabbitMq:Port"] = rabbit.GetMappedPublicPort(5672).ToString(CultureInfo.InvariantCulture),
            ["RabbitMq:Username"] = "n8n_e2e",
            ["RabbitMq:Password"] = rabbitPassword,
            ["Providers:GitHub:Enabled"] = "false",
            ["Providers:LocalCopilotCli:Enabled"] = "false",
        };
        configure(settings);
        var factory = new WebApplicationFactory<T>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development").ConfigureLogging(logging => logging.ClearProviders());
            foreach (var setting in settings) builder.UseSetting(setting.Key, setting.Value);
            builder.ConfigureServices(collection =>
            {
                collection.Configure<MassTransitHostOptions>(options => options.WaitUntilStarted = true);
                services?.Invoke(collection);
            });
        });
        factory.UseKestrel(httpPort);
        hosts.Add(factory);
        using var startup = factory.CreateClient();
        return new(factory, $"http://127.0.0.1:{httpPort}/", $"http://127.0.0.1:{grpcPort}");
    }

    private async Task LoginAsync(string password)
    {
        client!.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("/api/identity/v1/auth/login", new { email = Email, password });
        AssertStatus(response, HttpStatusCode.OK, "Identity login through Gateway");
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
    }

    private async Task<T> PostAsync<T>(string path, object body, HttpStatusCode expected)
    {
        using var response = await client!.PostAsJsonAsync(path, body);
        AssertStatus(response, expected, path); // Never print a credential-bearing request/response.
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected, string operation) =>
        Assert.True(response.StatusCode == expected, $"{operation}: expected {(int)expected}, actual {(int)response.StatusCode}; body suppressed.");

    private async Task<bool> AdmissionTableExistsAsync()
    {
        await using var db = new NpgsqlConnection(postgres.GetConnectionString());
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass('integrations.n8n_dispatch_admissions') IS NOT NULL", db);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private async Task<N8nDispatchAdmission> AdmissionAsync(Guid connection)
    {
        await using var scope = migrationServices!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<N8nDispatchAdmission>()
            .AsNoTracking().SingleAsync(item => item.RuntimeConnectionId == connection);
    }

    private async Task<UpstreamExecution[]> ExecutionsAsync()
    {
        var query = await n8n.ExecAsync(["node", "-e", """
            const {DatabaseSync}=require('node:sqlite');
            const db=new DatabaseSync('/home/node/.n8n/database.sqlite',{readOnly:true});
            console.log(JSON.stringify(db.prepare('SELECT id,status FROM execution_entity WHERE workflowId=? ORDER BY id').all('AiCCN8nWebhookV1')));
            db.close();
            """]);
        Assert.True(query.ExitCode == 0, "Isolated n8n metadata query failed; output suppressed.");
        using var rows = JsonDocument.Parse(query.Stdout);
        return rows.RootElement.EnumerateArray().Select(row =>
            new UpstreamExecution(row.GetProperty("id").ToString(), row.GetProperty("status").GetString()!)).ToArray();
    }

    private async Task N8nCommandAsync(params string[] arguments)
    {
        var result = await n8n.ExecAsync(["n8n", .. arguments]);
        Assert.True(result.ExitCode == 0, "Isolated n8n import/publish failed; raw output suppressed.");
    }

    private DbContextOptions<T> Options<T>(string schema) where T : DbContext => new DbContextOptionsBuilder<T>()
        .UseNpgsql(postgres.GetConnectionString(), options => options.MigrationsHistoryTable("__EFMigrationsHistory", schema)).Options;
    private string PublicKeyPath => Path.Combine(temporaryDirectory, "public.pem");
    private string PrivateKeyPath => Path.Combine(temporaryDirectory, "private.pem");
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AiControlCenter.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        client?.Dispose();
        foreach (var host in Enumerable.Reverse(hosts)) await host.DisposeAsync();
        workerEvidence.Dispose();
        if (migrationServices is not null) await migrationServices.DisposeAsync();
        await n8n.DisposeAsync();
        await rabbit.DisposeAsync();
        await postgres.DisposeAsync();
        await network.DisposeAsync();
        if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true);
    }

    private sealed record Host<T>(WebApplicationFactory<T> Factory, string HttpAddress, string GrpcAddress) where T : class;
    private sealed record UpstreamExecution(string Id, string Status);

    private sealed class FixturePermission
    {
        private Binding? allowed;
        public void Allow(Guid owner, Guid connection) => Volatile.Write(ref allowed, new(owner, connection));
        public bool Allows(AgentRuntimeConnection connection) => Volatile.Read(ref allowed) is { } binding
            && binding.Owner == connection.OwnerUserId && binding.Connection == connection.Id;
        private sealed record Binding(Guid Owner, Guid Connection);
    }

    // Only test-host capability metadata is changed for one fixture identity. Start/health/persistence,
    // policy validation, secret decryption and JWT webhook transport are the production implementation.
    private sealed class FixtureAdapter(IAgentRuntimeAdapter inner, FixturePermission permission) : IAgentRuntimeAdapter
    {
        public AgentRuntimeKind RuntimeType => inner.RuntimeType;
        public async Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection, string? secret, CancellationToken token)
        {
            var capabilities = await inner.GetCapabilitiesAsync(connection, secret, token);
            return permission.Allows(connection) ? capabilities with { VerifiedContract = true, Experimental = false } : capabilities;
        }
        public Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret, CancellationToken token) => inner.GetHealthAsync(connection, secret, token);
        public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret, AgentRuntimeStartRequest request, CancellationToken token) => inner.StartAsync(connection, secret, request, token);
        public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret, string id, CancellationToken token) => inner.GetStatusAsync(connection, secret, id, token);
        public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret, string id, string key, CancellationToken token) => inner.CancelAsync(connection, secret, id, key, token);
    }

    private sealed record Consumption(ExecuteAiAgentRunV1 Job, Guid? EnvelopeId, string Consumer, bool Redelivered);

    private sealed class WorkerEvidence : IReceiveObserver, IDisposable
    {
        private readonly ConcurrentQueue<Consumption> completed = new();
        private readonly SemaphoreSlim available = new(0);
        private ConcurrentQueue<Exception>? faults;
        private ConnectHandle? handle;
        public int Count => completed.Count;
        public void Attach(IBus bus, ConcurrentQueue<Exception> errors)
        {
            faults = errors;
            handle = bus.ConnectReceiveObserver(this);
        }
        public async Task<Consumption> WaitAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (completed.Count < count) await available.WaitAsync(timeout.Token);
            return completed.ToArray()[count - 1];
        }
        public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostConsume<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType) where T : class
        {
            if (consumerType.EndsWith(nameof(AiAgentRunConsumer), StringComparison.Ordinal)
                && context.Message is ExecuteAiAgentRunV1 job)
            {
                completed.Enqueue(new(job, context.MessageId, nameof(AiAgentRunConsumer), context.ReceiveContext.Redelivered));
                available.Release();
            }
            return Task.CompletedTask;
        }
        public Task ConsumeFault<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType, Exception exception) where T : class
        {
            faults!.Enqueue(exception);
            available.Release();
            return Task.CompletedTask;
        }
        public Task ReceiveFault(ReceiveContext context, Exception exception)
        {
            faults!.Enqueue(exception);
            available.Release();
            return Task.CompletedTask;
        }
        public void Dispose() { handle?.Disconnect(); available.Dispose(); }
    }
}
