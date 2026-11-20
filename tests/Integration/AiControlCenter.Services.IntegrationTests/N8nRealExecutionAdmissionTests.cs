using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

namespace AiControlCenter.Services.IntegrationTests;

// Real n8n execution-count evidence, not an HTTP call-count assertion. No AI nodes/credentials.
public sealed class N8nRealExecutionAdmissionTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string signingSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    private readonly IContainer n8n;
    private readonly ITestOutputHelper output;

    public N8nRealExecutionAdmissionTests(ITestOutputHelper output)
    {
        this.output = output;
        n8n = new ContainerBuilder(
        "docker.n8n.io/n8nio/n8n:2.47.5@sha256:e29e9cc965a16d07d989f115f729f8a1c7aff58688d4850247fa495d4d7aae2f")
        .WithPortBinding(5678, true)
        .WithCreateParameterModifier(parameters =>
        {
            var bindings = parameters.HostConfig?.PortBindings?["5678/tcp"]
                ?? throw new InvalidOperationException("Isolated n8n port binding is required.");
            foreach (var binding in bindings)
                binding.HostIP = "127.0.0.1";
        })
        .WithEnvironment("N8N_ENCRYPTION_KEY", Guid.NewGuid().ToString("N"))
        .WithEnvironment("N8N_DIAGNOSTICS_ENABLED", "false")
        .WithEnvironment("N8N_VERSION_NOTIFICATIONS_ENABLED", "false")
        .WithEnvironment("N8N_SECURE_COOKIE", "false")
        .WithEnvironment("N8N_RUNNERS_ENABLED", "true")
        .WithEnvironment("N8N_RUNNERS_MODE", "internal")
        .WithEnvironment("N8N_INSTANCE_OWNER_MANAGED_BY_ENV", "true")
        .WithEnvironment("N8N_INSTANCE_OWNER_EMAIL", "fixture@localhost.invalid")
        .WithEnvironment("N8N_INSTANCE_OWNER_FIRST_NAME", "Isolated")
        .WithEnvironment("N8N_INSTANCE_OWNER_LAST_NAME", "Fixture")
        // Public synthetic bcrypt fixture hash, not a user credential.
        .WithEnvironment("N8N_INSTANCE_OWNER_PASSWORD_HASH", "$2b$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy")
        .WithResourceMapping(Workflow(), "/tmp/workflow.json")
        .WithResourceMapping(Credentials(signingSecret), "/tmp/credentials.json")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request =>
            request.ForPort(5678).ForPath("healthz/readiness")))
        .Build();
    }

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await n8n.StartAsync();
        var credentialImport = await n8n.ExecAsync(["n8n", "import:credentials", "--input=/tmp/credentials.json"]);
        Assert.True(credentialImport.ExitCode == 0, "Isolated JWT credential import failed; output suppressed.");
        var imported = await n8n.ExecAsync(["n8n", "import:workflow", "--input=/tmp/workflow.json"]);
        Assert.True(imported.ExitCode == 0, "Isolated deterministic workflow import failed; output suppressed.");
        var published = await n8n.ExecAsync(["n8n", "publish:workflow", "--id=AiCCN8nWebhookV1"]);
        Assert.True(published.ExitCode == 0, "Isolated deterministic workflow publish failed; output suppressed.");
        await n8n.StopAsync();
        await n8n.StartAsync();
        await using var provider = N8nDurableAdmissionTests.Services(postgres.GetConnectionString());
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AiControlCenter.Integrations.Infrastructure.Persistence.IntegrationsDbContext>()
            .Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await n8n.DisposeAsync();
        await postgres.DisposeAsync();
    }

    [Fact]
    public async Task JwtConcurrentProcessesAndRestartCreateOneRealUpstreamExecution()
    {
        var connection = await ConnectionAsync();
        var request = N8nDurableAdmissionTests.Request(connection);
        await using var a = await StartProbeAsync(connection, request, "concurrent");
        await using var b = await StartProbeAsync(connection, request, "concurrent");
        await Task.WhenAll(a.SendAsync("go"), b.SendAsync("go"));
        var claims = await Task.WhenAll(a.WaitAsync("claim:"), b.WaitAsync("claim:"));
        Assert.Single(claims, claim => claim == "claim:owner");
        Assert.Single(claims, claim => claim == "claim:duplicate");
        var winner = claims[0] == "claim:owner" ? a : b;
        await winner.WaitAsync("barrier:before-http");
        var pending = await AdmissionAsync(connection);
        Assert.Equal("OutcomeUnknown", pending.Status);
        Assert.Null(pending.ResultJson);
        Assert.Empty(await ExecutionsAsync());
        // Both competing SQL inserts finished while the sole transport owner is still held.
        await winner.SendAsync("release");
        var results = await Task.WhenAll(a.ResultAsync(), b.ResultAsync());
        Assert.All(results, result => Assert.Equal("Succeeded", result.State));
        Assert.Equal(results[0], results[1]);
        var completed = await AdmissionAsync(connection);
        Assert.Equal("Completed", completed.Status);
        var stored = JsonSerializer.Deserialize<AgentRuntimeStartResult>(completed.ResultJson!);
        Assert.Equal(results[0].ExternalExecutionId, stored!.ExternalExecutionId);
        var execution = Assert.Single(await ExecutionsAsync());
        Assert.Equal(stored.ExternalExecutionId, execution.Id);
        Assert.Equal("success", execution.Status);
        await using var restarted = await StartProbeAsync(connection, request, "normal");
        await restarted.SendAsync("go");
        Assert.Equal(results[0], await restarted.ResultAsync());
        Assert.DoesNotContain("transport-dispatch", restarted.Events);
        Assert.Equal(execution, Assert.Single(await ExecutionsAsync()));
        output.WriteLine($"JWT concurrency: two OS processes, both SQL attempts observed; upstream count=1, id={execution.Id}, stored ID matched; third process replay count=1.");
    }

    [Theory]
    [InlineData("before-http", 0)]
    [InlineData("after-http", 1)]
    public async Task ForcedProcessCrashPreservesUnknownClaimWithoutRedispatch(string mode, int expectedCount)
    {
        var connection = await ConnectionAsync();
        var request = N8nDurableAdmissionTests.Request(connection);
        await using var child = await StartProbeAsync(connection, request, mode);
        await child.SendAsync("go");
        Assert.Equal("claim:owner", await child.WaitAsync("claim:"));
        var barrier = await child.WaitAsync("barrier:" + mode);
        var before = await AdmissionAsync(connection);
        Assert.Equal("OutcomeUnknown", before.Status);
        Assert.Null(before.ResultJson);
        Assert.Null(before.CompletedAt);
        var executionsBefore = await ExecutionsAsync();
        Assert.Equal(expectedCount, executionsBefore.Length);
        if (mode == "before-http") Assert.DoesNotContain("transport-dispatch", child.Events);
        else Assert.Equal("barrier:after-http:" + Assert.Single(executionsBefore).Id, barrier);

        var pid = child.Id;
        await child.KillAsync(); // Real TerminateProcess/SIGKILL, not Dispose or graceful shutdown.
        Assert.NotEqual(0, child.ExitCode);
        Assert.DoesNotContain(child.Events, item => item.StartsWith("result:", StringComparison.Ordinal));
        var afterKill = await AdmissionAsync(connection);
        Assert.Equal(before.ClaimToken, afterKill.ClaimToken);
        Assert.Equal(before.RequestHash, afterKill.RequestHash);
        Assert.Equal("OutcomeUnknown", afterKill.Status);
        Assert.Null(afterKill.ResultJson);
        Assert.Null(afterKill.CompletedAt);
        Assert.Equal(executionsBefore, await ExecutionsAsync());

        await using var restarted = await StartProbeAsync(connection, request, "normal");
        await restarted.SendAsync("go");
        Assert.Equal("claim:duplicate", await restarted.WaitAsync("claim:"));
        var replay = await restarted.ResultAsync();
        Assert.Equal("Ambiguous", replay.State);
        Assert.Equal("OutcomeUnknown", replay.Evidence);
        Assert.Equal("n8n_dispatch_outcome_unknown", replay.SafeErrorCode);
        Assert.DoesNotContain("transport-dispatch", restarted.Events);
        Assert.Equal(executionsBefore, await ExecutionsAsync());
        var afterReplay = await AdmissionAsync(connection);
        Assert.Equal(before.ClaimToken, afterReplay.ClaimToken);
        Assert.Equal("OutcomeUnknown", afterReplay.Status);
        Assert.Null(afterReplay.ResultJson);
        output.WriteLine($"Crash {mode}: barrier={barrier}; child PID={pid} force-killed, exit={child.ExitCode}; admission=OutcomeUnknown/result NULL before and after; upstream {expectedCount}->{expectedCount}; new process result=Ambiguous, no transport dispatch.");
    }

    [Fact]
    public async Task JwtWrongSignatureAndExpiredTokenAreRejectedBeforeWorkflowExecution()
    {
        var connection = await ConnectionAsync();
        var request = N8nDurableAdmissionTests.Request(connection);
        await using var child = await StartProbeAsync(connection, request, "normal", "synthetic-wrong-signing-key-for-negative-test");
        await child.SendAsync("go");
        var rejected = await child.ResultAsync();
        Assert.Equal("Failed", rejected.State);
        Assert.Equal("runtime_authentication_failed", rejected.SafeErrorCode);
        Assert.Empty(await ExecutionsAsync());

        var now = DateTimeOffset.UtcNow;
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var unsigned = Encode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}")) + "."
            + Encode(JsonSerializer.SerializeToUtf8Bytes(new
            {
                iss = "AiControlCenter.Integrations",
                aud = "AiControlCenter.N8n",
                sub = "synthetic-fixture",
                iat = now.AddMinutes(-2).ToUnixTimeSeconds(),
                exp = now.AddMinutes(-1).ToUnixTimeSeconds(),
            }));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingSecret));
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint + "/webhook/aicontrolcenter-agent-v1");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            unsigned + "." + Encode(hmac.ComputeHash(Encoding.ASCII.GetBytes(unsigned))));
        message.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        using var response = await client.SendAsync(message);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        Assert.Empty(await ExecutionsAsync());
        output.WriteLine("JWT negative controls: wrong HS256 signature and expired JWT rejected; upstream count=0.");
    }

    private string Endpoint => $"http://{n8n.Hostname}:{n8n.GetMappedPublicPort(5678)}";

    private async Task<AgentRuntimeConnection> ConnectionAsync()
    {
        await using var provider = N8nDurableAdmissionTests.Services(postgres.GetConnectionString());
        return await N8nDurableAdmissionTests.ConnectionAsync(provider, endpoint: Endpoint);
    }

    private async Task<N8nDispatchAdmission> AdmissionAsync(AgentRuntimeConnection connection)
    {
        await using var provider = N8nDurableAdmissionTests.Services(postgres.GetConnectionString());
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
            .Set<N8nDispatchAdmission>().AsNoTracking().SingleAsync(x => x.RuntimeConnectionId == connection.Id);
    }

    private async Task<Execution[]> ExecutionsAsync()
    {
        var query = await n8n.ExecAsync(["node", "-e", """
            const {DatabaseSync}=require('node:sqlite');
            const db=new DatabaseSync('/home/node/.n8n/database.sqlite',{readOnly:true});
            console.log(JSON.stringify(db.prepare('SELECT id,status FROM execution_entity WHERE workflowId=?').all('AiCCN8nWebhookV1')));
            db.close();
            """]);
        Assert.True(query.ExitCode == 0, "Read-only n8n execution metadata query failed; raw output suppressed.");
        using var executions = JsonDocument.Parse(query.Stdout);
        return executions.RootElement.EnumerateArray().Select(item =>
            new Execution(item.GetProperty("id").ToString(), item.GetProperty("status").GetString()!)).ToArray();
    }

    private Task<Probe> StartProbeAsync(AgentRuntimeConnection connection, AgentRuntimeStartRequest request,
        string mode, string? secret = null) => Probe.StartAsync(new
        {
            Database = postgres.GetConnectionString(),
            ConnectionId = connection.Id,
            Secret = secret ?? signingSecret,
            Request = request,
            Mode = mode,
        });

    private sealed record Execution(string Id, string Status);
    private sealed record ProbeResult(string State, string Evidence, string? ExternalExecutionId, string? SafeErrorCode);

    private static byte[] Credentials(string secret) => JsonSerializer.SerializeToUtf8Bytes(new[]
    {
        new { id = "AiCCN8nJwtV1", name = "AiControlCenter runtime webhook JWT v1", type = "jwtAuth",
            data = new { keyType = "passphrase", secret, algorithm = "HS256" } },
    });

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AiControlCenter.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static byte[] Workflow()
    {
        // Exact production workflow bytes: JWT authentication is not removed or altered.
        return File.ReadAllBytes(Path.Combine(RepositoryRoot(), "docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json"));
    }

    private sealed class Probe : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Channel<string> messages = Channel.CreateUnbounded<string>();
        private readonly Task readOutput;
        private readonly Task drainError;
        private readonly ConcurrentQueue<string> events = new();
        public string[] Events => events.ToArray();
        public int Id => process.Id;
        public int ExitCode => process.ExitCode;

        private Probe(Process process)
        {
            this.process = process;
            readOutput = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    // The executable emits only an allowlisted protocol; never forward arbitrary child output.
                    if (line.Length > 2048 || !(line == "ready" || line == "probe_failed"
                        || line == "transport-dispatch" || line.StartsWith("claim:", StringComparison.Ordinal)
                        || line.StartsWith("barrier:", StringComparison.Ordinal) || line.StartsWith("result:", StringComparison.Ordinal)))
                    {
                        messages.Writer.TryComplete(new InvalidOperationException("Unexpected probe output; suppressed."));
                        return;
                    }
                    events.Enqueue(line);
                    await messages.Writer.WriteAsync(line);
                }
                messages.Writer.TryComplete();
            });
            drainError = Task.Run(async () => { while (await process.StandardError.ReadLineAsync() is not null) { } });
        }

        public static async Task<Probe> StartAsync(object configuration)
        {
            var buildConfiguration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var assembly = Path.Combine(RepositoryRoot(), "tests/Fixtures/AiControlCenter.N8nDispatchProbe/bin",
                buildConfiguration, "net10.0/AiControlCenter.N8nDispatchProbe.dll");
            Assert.True(File.Exists(assembly), "Build the test-only N8nDispatchProbe project before running tests.");
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add(assembly); // No connection string, signing secret or request in arguments.
            var child = new Probe(Process.Start(info) ?? throw new InvalidOperationException("Probe failed to start."));
            try
            {
                await child.SendAsync(JsonSerializer.Serialize(configuration));
                await child.WaitAsync("ready");
                return child;
            }
            catch { await child.DisposeAsync(); throw; }
        }

        public async Task SendAsync(string command)
        {
            await process.StandardInput.WriteLineAsync(command);
            await process.StandardInput.FlushAsync();
        }

        public async Task<string> WaitAsync(string prefix)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await foreach (var line in messages.Reader.ReadAllAsync(timeout.Token))
            {
                Assert.NotEqual("probe_failed", line);
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            }
            throw new InvalidOperationException("Probe exited before the expected safe marker.");
        }

        public async Task<ProbeResult> ResultAsync()
        {
            var result = JsonSerializer.Deserialize<ProbeResult>((await WaitAsync("result:"))[7..])!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, process.ExitCode);
            return result;
        }

        public async Task KillAsync()
        {
            Assert.False(process.HasExited); // Only this test-created process is ever targeted.
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await readOutput;
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited) await KillAsync();
            await Task.WhenAll(readOutput, drainError);
            process.Dispose();
        }
    }
}
