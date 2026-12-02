using System.Net.Http.Json;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using AiControlCenter.Integrations.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// Test-only executable in a separate client container. No production service references it.
try
{
    using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var ct = watchdog.Token;
    var settings = JsonDocument.Parse(await File.ReadAllTextAsync("/fixture/settings.json", ct)).RootElement;
    var paired = JsonSerializer.Deserialize<OpenClawPairedMaterial>(await File.ReadAllTextAsync("/fixture/paired.json", ct))!;
    var pin = JsonDocument.Parse(await File.ReadAllTextAsync("/fixture/tls-pin.json", ct)).RootElement.GetProperty("fingerprint").GetString()!.Replace(":", "");
    var services = new ServiceCollection(); services.AddLogging(); services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo("/tmp/probe-keys"));
    services.AddSingleton<IProviderCredentialProtector, ProviderCredentialProtector>();
    var password = settings.GetProperty("databasePassword").GetString();
    services.AddDbContext<IntegrationsDbContext>(o => o.UseNpgsql($"Host=postgres;Database=probe;Username=probe;Password={password}",
        n => n.MigrationsHistoryTable("__EFMigrationsHistory", "integrations")));
    await using var provider = services.BuildServiceProvider(validateScopes: true);
    var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw, "transport fixture",
        "https://gateway:18789", null, null, JsonSerializer.Serialize(new { tlsSha256 = pin }), DateTimeOffset.UtcNow);
    await using (var scope = provider.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        await db.Database.MigrateAsync(ct); db.Add(connection); await db.SaveChangesAsync(ct);
    }
    var policy = new AgentRuntimeEndpointPolicy(new HashSet<string> { "gateway" });
    var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
    var credentials = new OpenClawCredentialStore(scopeFactory, provider.GetRequiredService<IProviderCredentialProtector>(), policy);
    if (args.Contains("--onboarding-only", StringComparer.Ordinal))
        return await OpenClawOnboardingProbe.RunAsync(provider, connection, paired, pin, policy, settings, ct);
    await credentials.ImportPairedAsync(connection.OwnerUserId, connection.Id, 1, paired, ct);
    var seed = Convert.FromBase64String(paired.PrivateSeedBase64);
    var deviceId = OpenClawDeviceProof.DeviceId(seed);
    var canonical = OpenClawDeviceProof.Canonical(deviceId, 123456789, paired.DeviceToken, "fixture-interop-nonce");
    await File.WriteAllTextAsync("/fixture/proof.json", JsonSerializer.Serialize(new { deviceId, canonical,
        publicKey = OpenClawDeviceProof.Base64Url(OpenClawDeviceProof.PublicKey(seed)), signature = OpenClawDeviceProof.Sign(seed, canonical) }), ct);
    System.Security.Cryptography.CryptographicOperations.ZeroMemory(seed);
    var factory = new OpenClawWebSocketSessionFactory(policy, new() { ReadTimeout = TimeSpan.FromSeconds(10) });
    var store = new OpenClawExecutionStore(scopeFactory);
    var runtime = new OpenClawInternalRuntime(credentials, store, factory, policy);
    var request = new AgentRuntimeStartRequest(connection.OwnerUserId, Guid.NewGuid(), 1, "fixture-operation", "fixture-correlation",
        Guid.NewGuid().ToString("N"), settings.GetProperty("userInput").GetString()!, null, DateTimeOffset.UtcNow.AddMinutes(2), null, null, Guid.NewGuid());
    var instructions = new OpenClawSystemInstructions(OpenClawSystemInstructionMode.AdditionalSystemInstructions,
        settings.GetProperty("additionalInstructions").GetString());
    var accepted = await runtime.StartAsync(connection.Id, request, instructions, ct);
    Require(accepted.State == AgentRuntimeExecutionState.Submitted && accepted.ExternalExecutionId is not null,
        accepted.SafeErrorCode ?? "acceptance_not_persisted");
    var binding = await store.FindAsync(connection.OwnerUserId, connection.Id, request.ExecutionId!.Value, request.IdempotencyKey, ct);
    Require(binding is not null && binding.UpstreamRunId == accepted.ExternalExecutionId && binding.Status == "Accepted", "accepted_binding_missing");
    // Start's await-using has already disposed/aborted the primary WebSocket.
    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
    http.DefaultRequestHeaders.Add("X-Fixture-Control", settings.GetProperty("controlKey").GetString());
    JsonElement before;
    do
    {
        before = await http.GetFromJsonAsync<JsonElement>("http://local-backend:9000/fixture/status", ct);
        if (before.GetProperty("completionCount").GetInt32() > 0)
            Require(before.GetProperty("events").EnumerateArray().Where(x => x.GetProperty("kind").GetString() == "completion")
                .All(x => x.GetProperty("instructions").EnumerateObject().All(p => p.Value.GetBoolean())), "instruction_roles_not_preserved");
        if (before.GetProperty("pending").GetInt32() == 1) break;
        await Task.Delay(50, ct);
    } while (true);
    var waiting = await runtime.ObserveAsync(connection.OwnerUserId, connection.Id, request.ExecutionId.Value, ct);
    Require(waiting.State == AgentRuntimeExecutionState.Submitted && waiting.SafeErrorCode is null, waiting.SafeErrorCode ?? "wait_not_nonterminal");
    using var release = await http.PostAsync("http://local-backend:9000/fixture/release", null, ct); release.EnsureSuccessStatusCode();
    AgentRuntimeStatusResult terminal;
    do
    {
        terminal = await runtime.ObserveAsync(connection.OwnerUserId, connection.Id, request.ExecutionId.Value, ct);
        if (terminal.State != AgentRuntimeExecutionState.Submitted) break;
        Require(terminal.SafeErrorCode is null, terminal.SafeErrorCode ?? "observation_failed");
    } while (true);
    Require(terminal.State == AgentRuntimeExecutionState.Succeeded && terminal.Output == "OPENCLAW_LOCAL_BACKEND_OK", terminal.SafeErrorCode ?? "result_not_confirmed");
    var replay = await new OpenClawInternalRuntime(credentials, store, factory, policy).StartAsync(connection.Id, request, instructions, ct);
    Require(replay.State == AgentRuntimeExecutionState.Succeeded && replay.ExternalExecutionId == accepted.ExternalExecutionId, "terminal_replay_failed");
    var conflict = await runtime.StartAsync(connection.Id, request, instructions with { Text = "synthetic changed instruction" }, ct);
    Require(conflict.SafeErrorCode == "openclaw_execution_content_conflict" && conflict.Output is null, "instruction_change_not_rejected");
    var after = await http.GetFromJsonAsync<JsonElement>("http://local-backend:9000/fixture/status", ct);
    Require(after.GetProperty("completionCount").GetInt32() == 1, "completion_count_mismatch");
    Require(after.GetProperty("events").EnumerateArray().All(x => !x.TryGetProperty("toolCount", out var count) || count.GetInt32() == 0), "unexpected_tools");
    binding = await store.FindAsync(connection.OwnerUserId, connection.Id, request.ExecutionId.Value, request.IdempotencyKey, ct);
    Require(binding is not null && binding.Status == "Terminal" && binding.ReceiptTurnId is not null
        && binding.UpstreamRunId == accepted.ExternalExecutionId && binding.ResultJson is not null, "terminal_binding_missing");
    Require(!JsonSerializer.Serialize(binding).Contains(instructions.Text!, StringComparison.Ordinal)
        && !JsonSerializer.Serialize(binding).Contains(request.Input, StringComparison.Ordinal), "raw_prompt_in_binding");
    var roleChecks = after.GetProperty("events").EnumerateArray().Single(x => x.GetProperty("kind").GetString() == "completion").GetProperty("instructions");
    var evidence = new { verdict = "PASS", version = "2026.11.3", protocol = 4, transport = "ClientWebSocket / WSS / device-token-only",
        scopes = new[] { "operator.read", "operator.write" }, request.RunId, request.ExecutionId,
        upstreamRunId = accepted.ExternalExecutionId, accepted = accepted.State.ToString(), primarySocketClosed = true,
        readFromNewSocket = true, beforeRelease = waiting.State.ToString(), terminal = terminal.State.ToString(), terminal.Output,
        bindingStatus = binding!.Status, receiptTurnId = binding.ReceiptTurnId,
        completions = after.GetProperty("completionCount").GetInt32(), changedInstructionsRejected = true,
        baseRulesInSystem = roleChecks.GetProperty("baseRulesInSystem").GetBoolean(),
        additionalInSystem = roleChecks.GetProperty("additionalInSystem").GetBoolean(),
        userInputInUser = roleChecks.GetProperty("userInputInUser").GetBoolean(),
        additionalNotInUser = roleChecks.GetProperty("additionalNotInUser").GetBoolean(),
        userInputNotInSystem = roleChecks.GetProperty("userInputNotInSystem").GetBoolean() };
    await File.WriteAllTextAsync("/fixture/evidence.json", JsonSerializer.Serialize(evidence), ct);
    Console.WriteLine(JsonSerializer.Serialize(evidence)); return 0;
}
catch (Exception e)
{
    Console.WriteLine(JsonSerializer.Serialize(new { verdict = "FAIL", type = e.GetType().Name,
        code = e is OpenClawTransportException typed ? typed.Code
            : e is OpenClawConnectionException onboarding ? onboarding.Code : "probe_assertion_failed" })); return 1;
}
static void Require(bool value, string code) { if (!value) throw new OpenClawTransportException(code); }
