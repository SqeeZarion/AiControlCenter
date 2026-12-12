using System.Diagnostics;
using System.Text.Json;
using Xunit.Abstractions;

namespace AiControlCenter.Services.IntegrationTests;

// Real pinned runtime, native .NET transport in another container, WSS, official out-of-app pairing.
// NOT application-image Gateway/Worker E2E. No production gate is replaced or opened.
public sealed class OpenClawTransportE2eTests(ITestOutputHelper output)
{
    private const string Image = "ghcr.io/openclaw/openclaw@sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b";
    [Fact]
    public Task PairedWssTransportPreservesAdditionalInstructionsAndRecoversWithoutSecondAgent() => RunScenario(false);
    [Fact]
    public Task PairedDeviceImportAndStoredReconnectNeverDispatchAgentOrModel() => RunScenario(true);

    private async Task RunScenario(bool onboardingOnly)
    {
        var repo = FindRepository();
        var root = Path.Combine(Path.GetTempPath(), "aicc-openclaw-transport-" + Guid.NewGuid().ToString("N"));
        var fixture = Path.Combine(root, "fixture"); Directory.CreateDirectory(fixture);
        var transportFiles = Path.Combine(root, "transport-only"); Directory.CreateDirectory(transportFiles);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repo, "tests/Fixtures/OpenClawTransport")))
            File.Copy(file, Path.Combine(fixture, Path.GetFileName(file)));
        var project = "aicc-oc-transport-" + Guid.NewGuid().ToString("N")[..10];
        var empty = Path.Combine(root, "empty.env"); await File.WriteAllTextAsync(empty, "ISOLATED_TEST_ONLY=1\n");
        var probe = Path.Combine(root, "probe");
        await Run("dotnet", ["publish", Path.Combine(repo, "tests/Fixtures/AiControlCenter.OpenClawTransportProbe"), "-c", "Release", "--no-restore", "--disable-build-servers", "-o", probe], "publish", 120);
        // Pure file generation runs as the test-host user. A container's node UID cannot
        // write a Linux runner's 0755 temporary directory; image pull is not preparation.
        await Run("node", [Path.Combine(fixture, "setup.mjs"), "prepare", fixture], "prepare", 30);
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "settings.json")));
        var password = settings.RootElement.GetProperty("databasePassword").GetString();
        // Execution client MUST NOT receive the pairing bootstrap token or backend provider credential.
        await File.WriteAllTextAsync(Path.Combine(transportFiles, "settings.json"), JsonSerializer.Serialize(new
        {
            databasePassword = password,
            controlKey = settings.RootElement.GetProperty("controlKey").GetString(),
            additionalInstructions = settings.RootElement.GetProperty("additionalInstructions").GetString(),
            userInput = settings.RootElement.GetProperty("userInput").GetString(),
        }));
        var compose = new
        {
            services = new Dictionary<string, object>
            {
                ["init"] = new
                {
                    image = Image,
                    user = "0:0",
                    entrypoint = new[] { "node", "/fixture/setup.mjs", "init" },
                    cap_drop = new[] { "ALL" },
                    cap_add = new[] { "CHOWN", "FOWNER", "DAC_OVERRIDE" },
                    security_opt = new[] { "no-new-privileges:true" },
                    volumes = new[] { Mount(fixture, "/fixture"), Mount(transportFiles, "/transport-state"), "gateway_state:/gateway-state", "client_state:/client-state" },
                    networks = new[] { "isolated" }
                },
                ["postgres"] = new
                {
                    image = "postgres:17.5-alpine",
                    environment = new { POSTGRES_DB = "probe", POSTGRES_USER = "probe", POSTGRES_PASSWORD = password },
                    volumes = new[] { "database:/var/lib/postgresql/data" },
                    networks = new[] { "isolated" },
                    healthcheck = new { test = new[] { "CMD-SHELL", "pg_isready -U probe -d probe" }, interval = "2s", timeout = "2s", retries = 30 }
                },
                ["local-backend"] = new
                {
                    image = Image,
                    entrypoint = new[] { "node", "/fixture/backend.mjs" },
                    cap_drop = new[] { "ALL" },
                    read_only = true,
                    volumes = new[] { Mount(fixture, "/fixture", true) },
                    networks = new[] { "isolated" },
                    depends_on = new Dictionary<string, object> { ["init"] = new { condition = "service_completed_successfully" } },
                    healthcheck = new { test = new[] { "CMD", "node", "-e", "fetch('http://127.0.0.1:9000/healthz').then(r=>process.exit(r.ok?0:1)).catch(()=>process.exit(1))" }, interval = "2s", timeout = "2s", retries = 30 }
                },
                ["gateway"] = new
                {
                    image = Image,
                    command = new[] { "node", "openclaw.mjs", "gateway", "--bind", "lan", "--port", "18789" },
                    cap_drop = new[] { "ALL" },
                    security_opt = new[] { "no-new-privileges:true" },
                    volumes = new[] { Mount(fixture, "/fixture", true), "gateway_state:/home/node/.openclaw" },
                    networks = new[] { "isolated" },
                    depends_on = new Dictionary<string, object> { ["init"] = new { condition = "service_completed_successfully" }, ["local-backend"] = new { condition = "service_healthy" } },
                    healthcheck = new { test = new[] { "CMD", "node", "-e", "const s=require('net').connect(18789,'127.0.0.1',()=>{s.end();process.exit(0)});s.on('error',()=>process.exit(1));setTimeout(()=>process.exit(1),1500)" }, interval = "2s", timeout = "2s", retries = 60 }
                },
                ["pairing-client"] = new
                {
                    image = Image,
                    entrypoint = new[] { "node", "-e", "setInterval(()=>{},60000)" },
                    healthcheck = new { disable = true },
                    cap_drop = new[] { "ALL" },
                    volumes = new[] { Mount(fixture, "/fixture"), Mount(transportFiles, "/transport-state"), "client_state:/home/node/.openclaw" },
                    networks = new[] { "isolated" },
                    depends_on = new Dictionary<string, object> { ["init"] = new { condition = "service_completed_successfully" } }
                },
                ["transport"] = new
                {
                    image = "mcr.microsoft.com/dotnet/aspnet:10.0-alpine",
                    user = "1000:1000",
                    entrypoint = new[] { "dotnet", "/probe/AiControlCenter.OpenClawTransportProbe.dll" },
                    environment = new { DOTNET_SYSTEM_GLOBALIZATION_INVARIANT = "1" },
                    cap_drop = new[] { "ALL" },
                    security_opt = new[] { "no-new-privileges:true" },
                    volumes = new[] { Mount(transportFiles, "/fixture"), Mount(probe, "/probe", true) },
                    networks = new[] { "isolated" }
                },
            },
            volumes = new { gateway_state = new { }, client_state = new { }, database = new { } },
            networks = new { isolated = new { @internal = true } },
        };
        var composeFile = Path.Combine(root, "compose.json"); await File.WriteAllTextAsync(composeFile, JsonSerializer.Serialize(compose));
        string[] Args(params string[] args) => ["compose", "--env-file", empty, "--project-name", project, "--file", composeFile, .. args];
        try
        {
            await Run("docker", Args("up", "--detach", "--wait", "--wait-timeout", "150", "gateway", "postgres", "pairing-client"), "start-isolated-project", 180);
            var enrollment = LastJson(await Run("docker", Args("exec", "-T", "pairing-client", "node", "/fixture/setup.mjs", "enroll"), "pairing-request", 40));
            Assert.True(enrollment.GetProperty("pairingRequired").GetBoolean());
            var requestId = enrollment.GetProperty("requestId").GetString()!;
            var approved = LastJson(await Run("docker", Args("exec", "-T", "gateway", "node", "/fixture/setup.mjs", "approve", requestId), "official-pairing-approval", 40));
            Assert.True(approved.GetProperty("approved").GetBoolean());
            var paired = LastJson(await Run("docker", Args("exec", "-T", "pairing-client", "node", "/fixture/setup.mjs", "export"), "export-paired-material", 40));
            Assert.True(paired.GetProperty("paired").GetBoolean());
            // Keep private material under container UID 1000; the Linux test host can have
            // another UID and must not require world-readable keys or a writable private directory.
            await Run("docker", Args("exec", "-T", "pairing-client", "node", "-e",
                "const fs=require('fs');for(const name of ['paired.json','tls-pin.json'])fs.copyFileSync('/fixture/'+name,'/transport-state/'+name)"),
                "copy-paired-material", 20);
            var result = LastJson(await Run("docker", onboardingOnly
                ? Args("run", "--no-deps", "transport", "--onboarding-only") : Args("run", "--no-deps", "transport"), "dotnet-transport", 110));
            Assert.Equal("PASS", result.GetProperty("verdict").GetString());
            if (onboardingOnly)
            {
                Assert.True(result.GetProperty("imported").GetBoolean());
                Assert.True(result.GetProperty("reconnected").GetBoolean());
                Assert.True(result.GetProperty("deviceTokenOnly").GetBoolean());
                Assert.True(result.GetProperty("encrypted").GetBoolean());
                Assert.True(result.GetProperty("unsupported").GetBoolean());
                Assert.Equal(2, result.GetProperty("handshakes").GetInt32());
                Assert.Equal(0, result.GetProperty("agentCalls").GetInt32());
                Assert.Equal(0, result.GetProperty("waitCalls").GetInt32());
                Assert.Equal(0, result.GetProperty("modelRequests").GetInt32());
                var emptyCount = LastJson(await Run("docker", Args("exec", "-T", "gateway", "node", "/fixture/setup.mjs", "count"), "upstream-run-count", 20));
                Assert.Equal(0, emptyCount.GetProperty("count").GetInt32());
                output.WriteLine("project=" + project);
                output.WriteLine(result.GetRawText()); // Probe constructs metadata-only evidence, never imported material.
                await File.WriteAllTextAsync(Path.Combine(root, "safe-onboarding-evidence.json"), JsonSerializer.Serialize(new { project, result, count = emptyCount }));
                return;
            }
            Assert.Equal("Succeeded", result.GetProperty("terminal").GetString());
            Assert.Equal("OPENCLAW_LOCAL_BACKEND_OK", result.GetProperty("Output").GetString());
            Assert.Equal(1, result.GetProperty("completions").GetInt32());
            Assert.True(result.GetProperty("baseRulesInSystem").GetBoolean());
            Assert.True(result.GetProperty("additionalInSystem").GetBoolean());
            Assert.True(result.GetProperty("userInputInUser").GetBoolean());
            Assert.True(result.GetProperty("additionalNotInUser").GetBoolean());
            Assert.True(result.GetProperty("userInputNotInSystem").GetBoolean());
            Assert.True(result.GetProperty("changedInstructionsRejected").GetBoolean());
            // Canonical proof contains a synthetic device token. Read it in place
            // under UID 1000's private 0700 directory, never in the shared fixture.
            var interop = LastJson(await Run("docker", Args("exec", "-T", "pairing-client", "node", "/fixture/setup.mjs", "interop"), "pinned-ed25519-interop", 20));
            Assert.True(interop.GetProperty("canonicalMatchesPinnedUpstream").GetBoolean());
            Assert.True(interop.GetProperty("nodeVerifiedDotNetSignature").GetBoolean());
            Assert.True(interop.GetProperty("proofReadFromPrivateDirectory").GetBoolean());
            Assert.True(interop.GetProperty("proofAbsentFromPublicFixture").GetBoolean());
            Assert.Equal(1000, interop.GetProperty("proofReaderUid").GetInt32());
            var denied = LastJson(await Run("docker", Args("exec", "-T", "--user", "1001:1001", "pairing-client", "node", "-e",
                "const fs=require('fs');let denied=false;try{fs.readFileSync('/transport-state/proof.json')}catch(e){denied=e.code==='EACCES'};if(!denied)process.exit(1);console.log(JSON.stringify({proofDeniedToOtherUid:true,publicProofAbsent:!fs.existsSync('/fixture/proof.json')}))"),
                "private-proof-other-uid-denied", 20));
            Assert.True(denied.GetProperty("proofDeniedToOtherUid").GetBoolean());
            Assert.True(denied.GetProperty("publicProofAbsent").GetBoolean());
            var count = LastJson(await Run("docker", Args("exec", "-T", "gateway", "node", "/fixture/setup.mjs", "count"), "upstream-run-count", 20));
            Assert.Equal(1, count.GetProperty("count").GetInt32());
            Assert.Equal(result.GetProperty("upstreamRunId").GetString(), count.GetProperty("upstreamRuns")[0].GetString());
            output.WriteLine("project=" + project);
            output.WriteLine(result.GetRawText()); // Explicitly allowlisted evidence, no credentials or wire frames.
            output.WriteLine("pinned_ed25519_interop=PASS; actual_gateway_upstream_runs=1; completion_POST=1");
            await File.WriteAllTextAsync(Path.Combine(root, "safe-evidence.json"), JsonSerializer.Serialize(new { project, result, interop, count }));
        }
        finally { await Run("docker", Args("stop", "--timeout", "10"), "stop-owned-project-only", 60); } // Preserve own volumes; never down -v/prune.
    }
    private static string Mount(string path, string target, bool readOnly = false) => path.Replace('\\', '/') + ":" + target + (readOnly ? ":ro" : "");
    private static JsonElement LastJson(string text) => JsonDocument.Parse(text.Split('\n').Last(x => x.TrimStart().StartsWith('{'))).RootElement.Clone();
    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AiControlCenter.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository not found.");
    }
    private static async Task<string> Run(string file, string[] arguments, string phase, int seconds)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        string result;
        try { await process.WaitForExitAsync(watchdog.Token); result = await stdout.WaitAsync(watchdog.Token); await stderr.WaitAsync(watchdog.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw new InvalidOperationException(phase + " watchdog expired"); }
        // Deliberately do not include unbounded CLI stdout/stderr in failure assertions.
        var safeCode = "none";
        if (process.ExitCode != 0)
        {
            try
            {
                var last = LastJson(result);
                if (last.TryGetProperty("code", out var code) && code.GetString() is { } value
                    && value.Length <= 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) safeCode = value;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }
        Assert.True(process.ExitCode == 0, phase + " failed with exit " + process.ExitCode + "; safeCode=" + safeCode + "; raw output suppressed");
        return result;
    }
}
