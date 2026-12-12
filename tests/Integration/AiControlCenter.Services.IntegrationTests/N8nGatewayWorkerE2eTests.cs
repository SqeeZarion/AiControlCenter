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
using Grpc.Core;
using Grpc.Net.Client;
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
// Real execution control/Admin API; only fixture DNS is bridged to the isolated container's random port.
public sealed partial class N8nGatewayWorkerE2eTests : IAsyncLifetime, IAsyncDisposable
{
    private const string AdmissionMigration = "20261119224454_AddN8nDispatchAdmissions";
    private const string GrantMigration = "20261122162957_AddN8nExecutionGrants";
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
    private readonly string inspectionKey = "n8n_api_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly string rabbitPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private readonly string temporaryDirectory = Path.Combine(Path.GetTempPath(), "aicc-n8n-e2e-" + Guid.NewGuid().ToString("N"));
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
                // Route to this daemon's host, not a Desktop DNS entry for another host.
                if (OperatingSystem.IsLinux())
                    parameters.HostConfig.ExtraHosts = ["host.docker.internal:host-gateway"];
            })
            .WithEnvironment("N8N_ENCRYPTION_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))
            .WithEnvironment("N8N_DIAGNOSTICS_ENABLED", "false")
            .WithEnvironment("N8N_VERSION_NOTIFICATIONS_ENABLED", "false")
            .WithEnvironment("N8N_SECURE_COOKIE", "false")
            .WithEnvironment("N8N_RUNNERS_ENABLED", "true")
            .WithEnvironment("N8N_RUNNERS_MODE", "internal")
            .WithEnvironment("NODE_FUNCTION_ALLOW_BUILTIN", "crypto")
            .WithEnvironment("N8N_BLOCK_ENV_ACCESS_IN_NODE", "false")
            .WithEnvironment("AICC_N8N_CALLBACK_KEYS_JSON", JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
            { ["e2e-callback-key"] = new() { ["1"] = callbackSecret } }))
            .WithEnvironment("N8N_INSTANCE_OWNER_MANAGED_BY_ENV", "true")
            .WithEnvironment("N8N_INSTANCE_OWNER_EMAIL", "fixture@localhost.invalid")
            .WithEnvironment("N8N_INSTANCE_OWNER_FIRST_NAME", "Isolated")
            .WithEnvironment("N8N_INSTANCE_OWNER_LAST_NAME", "Fixture")
            // Public synthetic fixture hash; no real account or host configuration.
            .WithEnvironment("N8N_INSTANCE_OWNER_PASSWORD_HASH", "$2b$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy")
            .WithResourceMapping(File.ReadAllBytes(Path.Combine(RepositoryRoot(),
                "docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json")), "/tmp/workflow.json")
            .WithResourceMapping(File.ReadAllBytes(Path.Combine(RepositoryRoot(),
                "docker/n8n/workflows/aicontrolcenter-n8n-async-v2.json")), "/tmp/async-workflow.json")
            .WithResourceMapping(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { id = "AiCCN8nJwtV1", name = "AiControlCenter runtime webhook JWT v1", type = "jwtAuth",
                    data = new { keyType = "passphrase", secret = signingSecret, algorithm = "HS256" } },
                new { id = "AiCCN8nAsyncJwtV2", name = "AiControlCenter async webhook JWT v2", type = "jwtAuth",
                    data = new { keyType = "passphrase", secret = signingSecret, algorithm = "HS256" } },
            }), "/tmp/credentials.json")
            .WithResourceMapping(Encoding.UTF8.GetBytes(inspectionKey), "/tmp/inspection-key")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request =>
                request.ForPort(5678).ForPath("healthz/readiness")))
            .Build();
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(temporaryDirectory);
        File.WriteAllText(Path.Combine(temporaryDirectory, "inspection.key"), inspectionKey);
        File.WriteAllText(Path.Combine(temporaryDirectory, "callback.key"), callbackSecret);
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
        await N8nCommandAsync("import:workflow", "--input=/tmp/async-workflow.json");
        await N8nCommandAsync("publish:workflow", "--id=AiCCN8nAsyncV2");
        var provisioned = await n8n.ExecAsync(["node", "-e", """
            const {DatabaseSync}=require('node:sqlite'), fs=require('node:fs'), crypto=require('node:crypto');
            const db=new DatabaseSync('/home/node/.n8n/database.sqlite');
            db.exec('PRAGMA busy_timeout=10000');
            const user=db.prepare('SELECT id FROM user WHERE email=?').get('fixture@localhost.invalid');
            db.prepare('INSERT INTO user_api_keys (id,userId,label,apiKey,scopes,audience) VALUES (?,?,?,?,?,?)')
              .run(crypto.randomUUID(),user.id,'isolated-read-only-inspection',fs.readFileSync('/tmp/inspection-key','utf8'),JSON.stringify(['workflow:read']),'public-api');
            db.close();
            """]);
        Assert.True(provisioned.ExitCode == 0, "Synthetic n8n read-only API key provisioning failed; output suppressed.");
        await n8n.StopAsync();
        await n8n.StartAsync();

        // Upgrade the actual previous schema with EF's migrator, never EnsureCreated.
        migrationServices = new ServiceCollection().AddDbContext<IntegrationsDbContext>(options =>
            options.UseNpgsql(postgres.GetConnectionString(), npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "integrations"))).BuildServiceProvider();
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
            Assert.Equal(previous.Append(AdmissionMigration).Append(GrantMigration)
                .Append("20261126231249_AddHermesExecutionGrants")
                .Append("20261129195611_AddOpenClawInternalBindings")
                .Append("20261201224706_AddOpenClawCredentialProfileRevision")
                .Append("20261202230806_AddOpenClawExecutionGrants")
                .Append("20261207001729_AddOpenClawGatewayHealthBinding"), upgraded);
            Assert.True(await AdmissionTableExistsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            output.WriteLine($"EF upgrade: {PreviousMigration} -> {AdmissionMigration} -> {GrantMigration} -> Hermes grants -> internal OpenClaw tables -> credential profile revision -> OpenClaw grants; table absent -> present; history +6; pending model changes=0.");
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
            settings["AgentRuntimes:N8nAsync:Enabled"] = "true";
            settings["AgentRuntimes:N8nAsync:CallbackUrl"] = $"http://host.docker.internal:{callbackRelayPort}/v1/agent-runtime-callbacks/n8n/v2";
            settings["InternalGrpc:ApiKey"] = workerKey;
            settings["AgentRuntimes:N8nVerification:Deployments:0:Endpoint"] = "http://" + N8nHost + ":5678";
            settings["AgentRuntimes:N8nVerification:Deployments:0:ApiKeyPath"] = Path.Combine(temporaryDirectory, "inspection.key");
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
            }).AddHttpMessageHandler(() => new AcceptanceBarrier(this));
        });
        var controlPlane = Start<ControlPlaneApiMarker>(settings =>
        {
            settings["ConnectionStrings:ControlPlaneDatabase"] = postgres.GetConnectionString();
            settings["IntegrationsGrpc:Address"] = integrations.GrpcAddress;
        });
        orchestrator = Start<OrchestratorApiMarker>(settings =>
        {
            settings["ConnectionStrings:OrchestratorDatabase"] = postgres.GetConnectionString();
            settings["AgentRuntimes:N8nAsync:Enabled"] = "true";
            settings["AgentRuntimes:N8nAsync:CallbackSecretPath"] = Path.Combine(temporaryDirectory, "callback.key");
            settings["AgentRuntimes:N8nAsync:Connections:0:OwnerUserId"] = Guid.NewGuid().ToString();
            settings["AgentRuntimes:N8nAsync:Connections:0:ConnectionId"] = Guid.NewGuid().ToString();
            settings["AgentRuntimes:N8nAsync:Connections:0:KeyReference"] = "startup-placeholder-key";
            settings["AgentRuntimes:N8nAsync:Connections:0:CurrentVersion"] = "1";
            settings["AgentRuntimes:N8nAsync:Connections:0:Keys:0:Version"] = "1";
            settings["AgentRuntimes:N8nAsync:Connections:0:Keys:0:SecretPath"] = Path.Combine(temporaryDirectory, "callback.key");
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
        await StartCallbackRelayAsync();
    }

    [Fact]
    public async Task AdminScopedGrantRevocationAndQueuedWorkerKeepOneJwtAuthenticatedN8nExecution()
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
            Assert.Equal("n8n_execution_disabled_or_configuration_changed", error.GetProperty("code").GetString());
        }
        Assert.Empty(await ExecutionsAsync());
        await using (var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator")))
            Assert.Empty(await db.AgentRuns.ToArrayAsync());
        output.WriteLine("Normal configuration: Experimental=true, Verified=false, SupportsIdempotency=false; Gateway agent mutation blocked; upstream all-status count=0, Runs=0.");

        using var developer = await OtherUserAsync("Developer");
        using (var denied = await developer.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
            new { enabled = true, version = connection.Version }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var otherAdmin = await OtherUserAsync("Admin");
        using (var denied = await otherAdmin.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
            new { enabled = true, version = connection.Version }))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        using (var enabled = await client.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
            new { enabled = true, version = connection.Version }))
        {
            AssertStatus(enabled, HttpStatusCode.OK, "Admin controlled grant");
            Assert.True((await enabled.Content.ReadFromJsonAsync<N8nExecutionAccess>(Json))!.Enabled);
        }
        var validated = await PostAsync<AgentRuntimeConnectionDto>(
            $"/api/integrations/v1/agent-runtimes/{connection.Id}/validate", new { }, HttpStatusCode.OK);
        Assert.Equal(AgentRuntimeConnectionStatus.Healthy, validated.Status);
        Assert.True(validated.Capabilities.Experimental);
        Assert.True(validated.Capabilities.ControlledExecutionEnabled);
        Assert.True(validated.Capabilities.VerifiedContract);
        // Restart the actual Integrations host on the same endpoints; no permission cache is restored.
        var restarted = integrations!.Factory.WithWebHostBuilder(_ => { });
        restarted.UseKestrel(new Uri(integrations.HttpAddress).Port);
        await integrations.Factory.DisposeAsync();
        hosts.Add(restarted);
        using (var startup = restarted.CreateClient()) { }
        integrations = integrations with { Factory = restarted };
        var restored = (await client.GetFromJsonAsync<AgentRuntimeConnectionDto[]>("/api/integrations/v1/agent-runtimes", Json))!;
        Assert.True(Assert.Single(restored).Capabilities.ControlledExecutionEnabled);

        var secondConnection = await PostAsync<AgentRuntimeConnectionDto>("/api/integrations/v1/agent-runtimes", new
        {
            runtimeType = "N8n",
            displayName = "Other blocked fixture connection",
            endpoint = "http://" + N8nHost + ":5678",
            secret = signingSecret,
            configurationJson = connection.ConfigurationJson,
        }, HttpStatusCode.Created);
        Assert.False(secondConnection.Capabilities.ControlledExecutionEnabled);
        Assert.False(secondConnection.Capabilities.VerifiedContract);
        var otherAgent = JsonSerializer.SerializeToNode(agentRequest, Json)!;
        otherAgent["runtimeConnectionId"] = secondConnection.Id;
        otherAgent["code"] = "other-blocked-n8n";
        using (var blocked = await client.PostAsJsonAsync("/api/control-plane/v1/agents", otherAgent))
            Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Empty(await ExecutionsAsync());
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

        // Real queued job held by an observer BEFORE the production consumer; no lifecycle DB edits.
        workerEvidence.HoldNext();
        var queued = await PostAsync<AgentRunDto>("/api/orchestrator/v1/runs", new
        { agentId = agent.GetProperty("id").GetGuid(), input = "queued before revoke" }, HttpStatusCode.Accepted);
        await workerEvidence.Held.WaitAsync(TimeSpan.FromSeconds(30));
        using (var revoked = await client.PutAsJsonAsync($"/api/integrations/v1/agent-runtimes/{connection.Id}/n8n-execution",
            new { enabled = false, version = validated.Version }))
            AssertStatus(revoked, HttpStatusCode.OK, "Admin revoke before queued job dispatch");
        workerEvidence.Release();
        Assert.Equal(queued.Id, (await workerEvidence.WaitAsync(3)).Job.RunId);
        var blockedQueued = await client.GetFromJsonAsync<AgentRunDto>($"/api/orchestrator/v1/runs/{queued.Id}", Json);
        Assert.Equal(AgentRunStatus.Failed, blockedQueued!.Status);
        Assert.Equal(RunStepStatus.Failed, Assert.Single(blockedQueued.Steps).Status);
        var queuedExternal = Assert.Single((await client.GetFromJsonAsync<ExternalExecutionDto[]>(
            $"/api/orchestrator/v1/runs/{queued.Id}/external-executions", Json))!);
        Assert.Equal(ExternalExecutionStatus.Failed, queuedExternal.Status);
        Assert.Null(queuedExternal.ExternalExecutionId);
        Assert.Equal("n8n_execution_disabled_or_configuration_changed", queuedExternal.SafeErrorCode);
        Assert.Equal(before, Assert.Single(await ExecutionsAsync()));

        var later = await PostAsync<AgentRunDto>("/api/orchestrator/v1/runs", new
        { agentId = agent.GetProperty("id").GetGuid(), input = "created after revoke" }, HttpStatusCode.Accepted);
        Assert.Equal(later.Id, (await workerEvidence.WaitAsync(4)).Job.RunId);
        Assert.Equal(AgentRunStatus.Failed, (await client.GetFromJsonAsync<AgentRunDto>(
            $"/api/orchestrator/v1/runs/{later.Id}", Json))!.Status);
        Assert.Equal(before, Assert.Single(await ExecutionsAsync()));
        Assert.Equal(admissionBefore.ResultJson, (await AdmissionAsync(connection.Id)).ResultJson);
        Assert.Equal(JsonSerializer.Serialize(finished, Json), JsonSerializer.Serialize(await client.GetFromJsonAsync<AgentRunDto>(
            $"/api/orchestrator/v1/runs/{run.Id}", Json), Json));
        output.WriteLine($"Grant authorization: non-Admin=403, foreign Admin=404. Queued Run={queued.Id} failed/denied with no upstream ID after barrier-controlled revocation; later Run={later.Id} failed; upstream remains 1 -> 1; historical successful Run unchanged.");

        // Production gRPC composition must also fail closed when Resolve reads the previous schema,
        // not only when the execution-control component itself encounters a missing table.
        await using (var scope = migrationServices!.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await db.GetService<IMigrator>().MigrateAsync(AdmissionMigration);
            using var channel = GrpcChannel.ForAddress(integrations.GrpcAddress);
            var runtime = new AiControlCenter.Grpc.Contracts.V1.AgentRuntimeExecution.AgentRuntimeExecutionClient(channel);
            var unavailable = await runtime.StartAsync(new AiControlCenter.Grpc.Contracts.V1.StartAgentRuntimeRequest
            {
                OwnerUserId = owner.ToString(),
                RuntimeConnectionId = connection.Id.ToString(),
                RuntimeType = "N8n",
                RunId = run.Id.ToString(),
                StepSequence = 1,
                OperationId = "schema-unavailable-probe",
                CorrelationId = "isolated-schema-unavailable-probe",
                IdempotencyKey = "schema-unavailable-probe",
                Input = "synthetic",
                DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"),
            }, new Metadata { { "x-worker-api-key", workerKey } });
            Assert.Equal("Failed", unavailable.State);
            Assert.Equal("NotStarted", unavailable.DispatchEvidence);
            Assert.Equal("n8n_execution_store_unavailable", unavailable.SafeErrorCode);
            Assert.Equal(before, Assert.Single(await ExecutionsAsync()));
            await db.Database.MigrateAsync();
        }
        output.WriteLine("Production Integrations gRPC with grant migration absent: Failed / NotStarted / n8n_execution_store_unavailable; webhook executions remain 1.");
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

    private async Task<HttpClient> OtherUserAsync(string role)
    {
        var email = Guid.NewGuid().ToString("N") + "@example.test";
        await PostAsync<JsonElement>("/api/identity/v1/users", new
        { email, displayName = "Synthetic " + role, temporaryPassword = BootstrapPassword, roles = new[] { role } }, HttpStatusCode.Created);
        var other = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = client!.BaseAddress };
        async Task Login(string password)
        {
            using var response = await other.PostAsJsonAsync("/api/identity/v1/auth/login", new { email, password });
            AssertStatus(response, HttpStatusCode.OK, "Synthetic user login");
            other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        }
        await Login(BootstrapPassword);
        using (var changed = await other.PostAsJsonAsync("/api/identity/v1/users/me/change-password",
            new { currentPassword = BootstrapPassword, newPassword = ChangedPassword }))
            AssertStatus(changed, HttpStatusCode.NoContent, "Synthetic user password change");
        await Login(ChangedPassword);
        return other;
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
        releaseCallback.TrySetResult();
        if (callbackRelay is not null) await callbackRelay.DisposeAsync();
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

    private sealed record Consumption(ExecuteAiAgentRunV1 Job, Guid? EnvelopeId, string Consumer, bool Redelivered);

    private sealed class WorkerEvidence : IReceiveObserver, IConsumeObserver, IDisposable
    {
        private readonly ConcurrentQueue<Consumption> completed = new();
        private readonly SemaphoreSlim available = new(0);
        private ConcurrentQueue<Exception>? faults;
        private ConnectHandle? handle;
        private ConnectHandle? consumeHandle;
        private bool holdNext;
        private readonly TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Held => held.Task;
        public void HoldNext() => holdNext = true;
        public void Release() => release.TrySetResult();
        public int Count => completed.Count;
        public void Attach(IBus bus, ConcurrentQueue<Exception> errors)
        {
            faults = errors;
            handle = bus.ConnectReceiveObserver(this);
            consumeHandle = bus.ConnectConsumeObserver(this);
        }
        public async Task<Consumption> WaitAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (completed.Count < count)
            {
                if (faults!.TryPeek(out var error))
                    throw new InvalidOperationException($"Production consumer fault: {error.GetType().Name}; raw details suppressed.");
                await available.WaitAsync(timeout.Token);
            }
            return completed.ToArray()[count - 1];
        }
        public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
        public Task PostReceive(ReceiveContext context) => Task.CompletedTask;
        public async Task PreConsume<T>(ConsumeContext<T> context) where T : class
        {
            if (holdNext && context.Message is ExecuteAiAgentRunV1)
            { holdNext = false; held.TrySetResult(); await release.Task.WaitAsync(context.CancellationToken); }
        }
        public Task PostConsume<T>(ConsumeContext<T> context) where T : class => Task.CompletedTask;
        public Task ConsumeFault<T>(ConsumeContext<T> context, Exception exception) where T : class => Task.CompletedTask;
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
        public void Dispose() { Release(); handle?.Disconnect(); consumeHandle?.Disconnect(); available.Dispose(); }
    }
}
