using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class OpenClawFoundationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await using var services = Services();
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.MigrateAsync();
    }
    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelIndependentInstancesCommitExactlyOneClaimBeforeStart(bool additionalInstructions)
    {
        await using var first = Services();
        await using var second = Services();
        var c = await Connection(first);
        await Import(first, c);
        var request = Request(c);
        var instructions = additionalInstructions
            ? new OpenClawSystemInstructions(OpenClawSystemInstructionMode.AdditionalSystemInstructions, "synthetic parallel rule")
            : OpenClawSystemInstructions.None;
        var factory = new Sessions { ConnectBarrier = new(2) };
        var a = Runtime(first, factory).StartAsync(c.Id, request, instructions, default);
        var b = Runtime(second, factory).StartAsync(c.Id, request, instructions, default);
        var results = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, factory.Starts);
        Assert.Contains(results, r => r.State == AgentRuntimeExecutionState.Submitted);
        Assert.All(results, r => Assert.Contains(r.State, new[] { AgentRuntimeExecutionState.Submitted, AgentRuntimeExecutionState.Ambiguous }));
        await using var scope = first.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var binding = Assert.Single(await db.Set<OpenClawExecutionBinding>().ToListAsync());
        Assert.Equal("Accepted", binding.Status);
        Assert.NotNull(binding.UpstreamRunId);
    }

    [Theory]
    [InlineData("Accepted")]
    [InlineData("Terminal")]
    [InlineData("OutcomeUnknown")]
    public async Task AdditionalInstructionsAreImmutableAcrossRedeliveryAndRestart(string state)
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var request = Request(c);
        var instructions = new OpenClawSystemInstructions(OpenClawSystemInstructionMode.AdditionalSystemInstructions, "synthetic immutable additional rule");
        var sessions = new Sessions { FailStart = state == "OutcomeUnknown", Terminal = state == "Terminal" };
        var started = await Runtime(services, sessions).StartAsync(c.Id, request, instructions, default);
        if (state == "Terminal") await Runtime(services, sessions).ObserveAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, default);
        var before = JsonSerializer.Serialize(await Store(services).FindAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, request.IdempotencyKey, default));
        Assert.False(before.Contains(instructions.Text!, StringComparison.Ordinal));
        Assert.False(before.Contains(request.Input, StringComparison.Ordinal));
        await using var restarted = Services();
        var runtime = Runtime(restarted, sessions);
        var replay = await runtime.StartAsync(c.Id, request, instructions, default);
        Assert.Equal(state == "Terminal" ? AgentRuntimeExecutionState.Succeeded : started.State, replay.State);
        Assert.Equal(started.ExternalExecutionId, replay.ExternalExecutionId);
        foreach (var changed in new[] { instructions with { Text = "different rule" }, OpenClawSystemInstructions.None })
        {
            var conflict = await runtime.StartAsync(c.Id, request, changed, default);
            Assert.Equal("openclaw_execution_content_conflict", conflict.SafeErrorCode);
            Assert.Null(conflict.Output);
        }
        Assert.Equal(1, sessions.Starts);
        Assert.Equal(state == "Terminal" ? 2 : 1, sessions.Connections);
        Assert.Equal(before, JsonSerializer.Serialize(await Store(restarted).FindAsync(c.OwnerUserId, c.Id,
            request.ExecutionId.Value, request.IdempotencyKey, default)));
    }
    [Fact]
    public async Task AcceptedButLostPersistIsUnknownAcrossRestartAndCannotSendAgain()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var factory = new Sessions();
        var store = new LoseAcceptance(Store(services));
        var request = Request(c);
        var result = await Runtime(services, factory, store).StartAsync(c.Id, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Null(result.ExternalExecutionId);
        await using var restarted = Services();
        var retry = await Runtime(restarted, factory).StartAsync(c.Id, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, retry.State);
        Assert.Equal(1, factory.Starts);
        var binding = await Store(restarted).FindAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, request.IdempotencyKey, default);
        Assert.Equal("OutcomeUnknown", binding!.Status);
        Assert.Null(binding.UpstreamRunId);
    }
    [Fact]
    public async Task CommittedClaimSurvivesCallerRollbackAndReplaysWithoutStart()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var factory = new Sessions { FailStart = true };
        var request = Request(c);
        using (var outer = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(AgentRuntimeExecutionState.Ambiguous,
                (await Runtime(services, factory).StartAsync(c.Id, request, default)).State);
            // Deliberately no Complete.
        }
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous,
            (await Runtime(services, factory).StartAsync(c.Id, request, default)).State);
        Assert.Equal(1, factory.Starts);
    }
    [Fact]
    public async Task StoredRunIdUsesNewReadOnlySessionTimeoutThenTerminalAndReplay()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var sessions = new Sessions();
        var request = Request(c);
        var started = await Runtime(services, sessions).StartAsync(c.Id, request, default);
        Assert.Equal(1, sessions.Disposed);
        await using var restarted = Services();
        var runtime = Runtime(restarted, sessions);
        var waiting = await runtime.ObserveAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, default);
        Assert.Equal(AgentRuntimeExecutionState.Submitted, waiting.State);
        sessions.Terminal = true;
        var terminal = await runtime.ObserveAsync(c.OwnerUserId, c.Id, request.ExecutionId.Value, default);
        Assert.Equal(AgentRuntimeExecutionState.Succeeded, terminal.State);
        Assert.Equal("fixed response", terminal.Output);
        var replay = await runtime.StartAsync(c.Id, request, default);
        Assert.Equal(terminal.Output, replay.Output);
        Assert.Equal(started.ExternalExecutionId, replay.ExternalExecutionId);
        Assert.Equal(1, sessions.Starts);
        Assert.Equal(2, sessions.Waits);
        Assert.Equal(3, sessions.Connections);
    }
    [Fact]
    public async Task MismatchedReceiptBecomesDurableAmbiguousNeverSuccessOrRedispatch()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var sessions = new Sessions { BadReceipt = true };
        var request = Request(c);
        var runtime = Runtime(services, sessions);
        await runtime.StartAsync(c.Id, request, default);
        var result = await runtime.ObserveAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal("openclaw_receipt_mismatch", result.SafeErrorCode);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, (await runtime.StartAsync(c.Id, request, default)).State);
        Assert.Equal(1, sessions.Starts);
    }
    [Fact]
    public async Task ContentConflictOwnerAndConnectionIsolationNeverReuseAnotherRun()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var sessions = new Sessions();
        var request = Request(c);
        var runtime = Runtime(services, sessions);
        await runtime.StartAsync(c.Id, request, default);
        var conflict = await runtime.StartAsync(c.Id, request with { Input = "different" }, default);
        Assert.Equal("openclaw_execution_content_conflict", conflict.SafeErrorCode);
        Assert.Equal("openclaw_connection_not_found", (await runtime.StartAsync(c.Id, request with { OwnerUserId = Guid.NewGuid() }, default)).SafeErrorCode);
        Assert.Equal("openclaw_connection_not_found", (await runtime.StartAsync(Guid.NewGuid(), request, default)).SafeErrorCode);
        Assert.Equal(1, sessions.Starts);
    }
    [Fact]
    public async Task EncryptedVersionedMaterialDoesNotFallbackAndUnavailableCredentialsCannotStart()
    {
        await using var services = Services();
        var c = await Connection(services);
        var material = Material();
        await Credentials(services).ImportPairedAsync(c.OwnerUserId, c.Id, 1, material, default);
        await using (var scope = services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawDeviceCredential>().SingleAsync();
            Assert.False(row.ProtectedMaterial.Contains(material.PrivateSeedBase64, StringComparison.Ordinal));
            Assert.False(row.ProtectedMaterial.Contains(material.DeviceToken, StringComparison.Ordinal));
        }
        await Credentials(services).ImportPairedAsync(c.OwnerUserId, c.Id, 2, Material(), default);
        await Credentials(services).RevokeAsync(c.OwnerUserId, c.Id, 2, default);
        Assert.Equal(1, (await Credentials(services).LoadAsync(c.OwnerUserId, c.Id, 1, null, default)).Version);
        var sessions = new Sessions();
        var result = await Runtime(services, sessions).StartAsync(c.Id, Request(c), default);
        Assert.Equal("openclaw_credentials_unavailable", result.SafeErrorCode);
        Assert.Equal(0, sessions.Starts);
        Assert.Equal(0, sessions.Connections);
        Assert.Equal("[protected OpenClaw paired material]", material.ToString());
    }
    [Fact]
    public async Task CredentialsRevokedDuringHandshakeAreRejectedBeforeAgentOrClaim()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var sessions = new Sessions { BeforeConnected = () => Credentials(services).RevokeAsync(c.OwnerUserId, c.Id, 1, default) };
        var request = Request(c);
        var result = await Runtime(services, sessions).StartAsync(c.Id, request, default);
        Assert.Equal("openclaw_credentials_unavailable", result.SafeErrorCode);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, sessions.Starts);
        Assert.Null(await Store(services).FindAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, request.IdempotencyKey, default));
    }
    [Fact]
    public async Task RevokedPinnedVersionCannotUseNewCredentialOrStartAgain()
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var sessions = new Sessions();
        var request = Request(c);
        var runtime = Runtime(services, sessions);
        await runtime.StartAsync(c.Id, request, default);
        await Credentials(services).ImportPairedAsync(c.OwnerUserId, c.Id, 2, Material(), default);
        await Credentials(services).RevokeAsync(c.OwnerUserId, c.Id, 1, default);
        var result = await runtime.ObserveAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, default);
        Assert.Equal(AgentRuntimeExecutionState.Submitted, result.State);
        Assert.Equal("openclaw_credentials_unavailable", result.SafeErrorCode);
        Assert.Equal(1, sessions.Connections);
        Assert.Equal(1, sessions.Starts);
        Assert.Equal(0, sessions.Waits);
    }
    [Fact]
    public async Task MissingMigrationFailsClosedBeforeAnySocketOrStart()
    {
        await using var services = Services();
        var c = await Connection(services);
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.ExecuteSqlRawAsync("DROP TABLE integrations.openclaw_execution_bindings");
        var sessions = new Sessions();
        var result = await Runtime(services, sessions).StartAsync(c.Id, Request(c), default);
        Assert.Equal("openclaw_store_unavailable", result.SafeErrorCode);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Equal(0, sessions.Connections);
        Assert.Equal(0, sessions.Starts);
    }

    [Theory]
    [InlineData("OutcomeUnknown")]
    [InlineData("Accepted")]
    [InlineData("Succeeded")]
    [InlineData("Failed")]
    public async Task ExpiredPersistedBindingReplaysWithoutTransportOrHistoryChanges(string state)
    {
        await using var services = Services();
        var c = await Connection(services);
        var (request, binding) = await SaveExpiredBinding(services, c, state);
        var before = JsonSerializer.Serialize(binding);
        var sessions = new Sessions();
        var result = await Runtime(services, sessions).StartAsync(c.Id, request, default);
        Assert.Equal(state switch
        {
            "OutcomeUnknown" => AgentRuntimeExecutionState.Ambiguous,
            "Accepted" => AgentRuntimeExecutionState.Submitted,
            "Succeeded" => AgentRuntimeExecutionState.Succeeded,
            _ => AgentRuntimeExecutionState.Failed,
        }, result.State);
        Assert.Equal(binding.UpstreamRunId, result.ExternalExecutionId);
        if (binding.ResultJson is not null)
        {
            var stored = JsonSerializer.Deserialize<AgentRuntimeStatusResult>(binding.ResultJson)!;
            Assert.Equal(stored.Output, result.Output);
            Assert.Equal(stored.SafeErrorCode, result.SafeErrorCode);
            Assert.Equal(stored.SafeError, result.SafeError);
        }
        Assert.Equal(0, sessions.Connections);
        Assert.Equal(0, sessions.Starts);
        Assert.Equal(0, sessions.Waits);
        Assert.Equal(before, JsonSerializer.Serialize(await Store(services).FindAsync(c.OwnerUserId, c.Id,
            request.ExecutionId!.Value, request.IdempotencyKey, default)));
        await using var scope = services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawExecutionBinding>().CountAsync());
    }

    [Fact]
    public async Task ExpiredAbsentBindingCannotCreateClaimOrUseTransport()
    {
        await using var services = Services();
        var c = await Connection(services);
        var request = Request(c) with { DeadlineAt = DateTimeOffset.UtcNow.AddHours(-1) };
        var sessions = new Sessions();
        var result = await Runtime(services, sessions).StartAsync(c.Id, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("openclaw_deadline_expired", result.SafeErrorCode);
        Assert.Equal(0, sessions.Connections);
        Assert.Equal(0, sessions.Starts);
        Assert.Equal(0, sessions.Waits);
        Assert.Null(await Store(services).FindAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, request.IdempotencyKey, default));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("connection")]
    [InlineData("execution")]
    public async Task ExpiredReplayCannotReadAnotherOwnerConnectionOrExecution(string mismatch)
    {
        await using var services = Services();
        var c = await Connection(services);
        var (request, binding) = await SaveExpiredBinding(services, c, "Succeeded");
        var before = JsonSerializer.Serialize(binding);
        var forged = mismatch switch
        {
            "owner" => request with { OwnerUserId = Guid.NewGuid() },
            "execution" => request with { ExecutionId = Guid.NewGuid() },
            _ => request,
        };
        var connectionId = mismatch == "connection" ? Guid.NewGuid() : c.Id;
        var sessions = new Sessions();
        var result = await Runtime(services, sessions).StartAsync(connectionId, forged, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Null(result.ExternalExecutionId);
        Assert.Null(result.Output);
        Assert.Equal(0, sessions.Connections);
        Assert.Equal(0, sessions.Starts);
        Assert.Equal(0, sessions.Waits);
        Assert.Equal(before, JsonSerializer.Serialize(await Store(services).FindAsync(c.OwnerUserId, c.Id,
            request.ExecutionId!.Value, request.IdempotencyKey, default)));
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("handshake")]
    [InlineData("claim")]
    public async Task DeadlineExpiringAtPreparationBarrierNeverSendsAgent(string phase)
    {
        await using var services = Services();
        var c = await Connection(services);
        await Import(services, c);
        var clock = new ControlledClock();
        var request = Request(c) with { DeadlineAt = clock.GetUtcNow().AddMinutes(1) };
        var sessions = new Sessions();
        if (phase == "handshake") sessions.BeforeConnected = () => { clock.Advance(); return Task.CompletedTask; };
        var actual = Store(services);
        var runtime = new OpenClawInternalRuntime(Credentials(services), new PreparationClockStore(actual, phase, clock), sessions, Policy, clock);
        var result = await runtime.StartAsync(c.Id, request, default);
        Assert.Equal(0, sessions.Starts);
        Assert.Equal(0, sessions.Waits);
        Assert.Equal(phase == "lookup" ? 0 : 1, sessions.Connections);
        var binding = await actual.FindAsync(c.OwnerUserId, c.Id, request.ExecutionId!.Value, request.IdempotencyKey, default);
        if (phase == "claim")
        {
            Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
            Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
            Assert.NotNull(binding);
            Assert.Equal("OutcomeUnknown", binding.Status);
            Assert.Null(binding.UpstreamRunId);
            var before = JsonSerializer.Serialize(binding);
            Assert.Equal(AgentRuntimeExecutionState.Ambiguous, (await runtime.StartAsync(c.Id, request, default)).State);
            Assert.Equal(before, JsonSerializer.Serialize(await actual.FindAsync(c.OwnerUserId, c.Id, request.ExecutionId.Value, request.IdempotencyKey, default)));
            Assert.Equal(1, sessions.Connections);
        }
        else
        {
            Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
            Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
            Assert.Equal("openclaw_deadline_expired", result.SafeErrorCode);
            Assert.Null(binding);
        }
    }
    [Fact]
    public async Task UpgradeAddsEmptyInternalTablesWithoutChangingLegacyUnsupportedConnection()
    {
        await using var services = Services();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var migrator = db.Database.GetService<IMigrator>();
        var connection = await Connection(services);
        var before = JsonSerializer.Serialize(await db.AgentRuntimeConnections.AsNoTracking().SingleAsync(x => x.Id == connection.Id));
        // Keep genuine legacy data/schema at upgrade without querying old columns through the latest ORM.
        await migrator.MigrateAsync("20261126231249_AddHermesExecutionGrants");
        await migrator.MigrateAsync();
        var saved = await db.AgentRuntimeConnections.AsNoTracking().SingleAsync(x => x.Id == connection.Id);
        Assert.Equal(before, JsonSerializer.Serialize(saved));
        Assert.Empty(await db.Set<OpenClawDeviceCredential>().ToListAsync());
        Assert.Empty(await db.Set<OpenClawExecutionBinding>().ToListAsync());
        Assert.Contains("20261129195611_AddOpenClawInternalBindings", await db.Database.GetAppliedMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
    }
    [Fact]
    public async Task ProductionAdapterRemainsUnsupported()
    {
        await using var services = Services();
        var c = await Connection(services);
        var adapter = new OpenClawAgentRuntimeAdapter();
        var capabilities = await adapter.GetCapabilitiesAsync(c, null, default);
        Assert.False(capabilities.SupportsStart);
        Assert.False(capabilities.VerifiedContract);
    }
    private ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(protection);
        services.AddSingleton<IProviderCredentialProtector, AiControlCenter.Integrations.Infrastructure.Security.ProviderCredentialProtector>();
        services.AddDbContext<IntegrationsDbContext>(o => o.UseNpgsql(postgres.GetConnectionString(), n => n.MigrationsHistoryTable("__EFMigrationsHistory", "integrations")));
        return services.BuildServiceProvider(validateScopes: true);
    }
    private static AgentRuntimeEndpointPolicy Policy => new(new HashSet<string> { "gateway" });
    private static OpenClawCredentialStore Credentials(ServiceProvider p) => new(p.GetRequiredService<IServiceScopeFactory>(), p.GetRequiredService<IProviderCredentialProtector>(), Policy);
    private static OpenClawExecutionStore Store(ServiceProvider p) => new(p.GetRequiredService<IServiceScopeFactory>());
    private static OpenClawInternalRuntime Runtime(ServiceProvider p, Sessions sessions, IOpenClawExecutionStore? store = null) => new(Credentials(p), store ?? Store(p), sessions, Policy);
    private static OpenClawPairedMaterial Material() => new()
    {
        PrivateSeedBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        DeviceToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
    };
    private static Task<int> Import(ServiceProvider p, AgentRuntimeConnection c) => Credentials(p).ImportPairedAsync(c.OwnerUserId, c.Id, 1, Material(), default);
    private static async Task<(AgentRuntimeStartRequest Request, OpenClawExecutionBinding Binding)> SaveExpiredBinding(
        ServiceProvider services, AgentRuntimeConnection connection, string state)
    {
        await Import(services, connection);
        var request = Request(connection) with { DeadlineAt = DateTimeOffset.UtcNow.AddHours(-1) };
        var binding = new OpenClawExecutionBinding
        {
            OwnerUserId = connection.OwnerUserId,
            RuntimeConnectionId = connection.Id,
            ExecutionId = request.ExecutionId!.Value,
            IdempotencyKey = request.IdempotencyKey,
            CredentialVersion = 1,
            ClaimToken = Guid.NewGuid(),
            EndpointHash = OpenClawEndpoint.Validate(connection, Policy).Hash,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            Status = state is "Succeeded" or "Failed" ? "Terminal" : state,
            UpstreamRunId = state == "OutcomeUnknown" ? null : "synthetic-retained-upstream",
            ReceiptTurnId = state is "Succeeded" or "Failed" ? "synthetic-retained-turn" : null,
            RequestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.OwnerUserId,
                request.RunId,
                request.ExecutionId,
                request.StepSequence,
                request.OperationId,
                request.IdempotencyKey,
                request.Input,
                request.SystemPrompt,
                request.DeadlineAt,
            }))),
        };
        if (binding.Status == "Terminal") binding.ResultJson = JsonSerializer.Serialize(new AgentRuntimeStatusResult(
            state == "Succeeded" ? AgentRuntimeExecutionState.Succeeded : AgentRuntimeExecutionState.Failed,
            state == "Succeeded" ? "synthetic retained result" : null,
            state == "Failed" ? "synthetic_retained_failure" : null, state == "Failed" ? "Synthetic retained error." : null, null));
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        db.Add(binding); await db.SaveChangesAsync();
        return (request, await db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync());
    }
    private static async Task<AgentRuntimeConnection> Connection(ServiceProvider p)
    {
        await using var scope = p.CreateAsyncScope();
        var c = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw, "fixture", "https://gateway:18789", null, null, "{}", DateTimeOffset.UtcNow);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>(); db.Add(c); await db.SaveChangesAsync(); return c;
    }
    private static AgentRuntimeStartRequest Request(AgentRuntimeConnection c) => new(c.OwnerUserId, Guid.NewGuid(), 1, "fixture-operation", "fixture-correlation",
        Guid.NewGuid().ToString("N"), "deterministic input", null, DateTimeOffset.UtcNow.AddMinutes(2), null, null, Guid.NewGuid());
    private sealed class Sessions : IOpenClawSessionFactory
    {
        internal int Starts, Waits, Connections, Disposed;
        internal bool FailStart, Terminal, BadReceipt;
        internal Barrier? ConnectBarrier;
        internal Func<Task>? BeforeConnected;
        private readonly string runId = Guid.NewGuid().ToString();
        public Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken ct) => Task.Run<IOpenClawSession>(async () =>
        {
            Interlocked.Increment(ref Connections);
            if (ConnectBarrier is not null && !ConnectBarrier.SignalAndWait(TimeSpan.FromSeconds(10), ct)) throw new TimeoutException();
            if (BeforeConnected is not null) await BeforeConnected();
            return new Session(this);
        }, ct);
        private sealed class Session(Sessions owner) : IOpenClawSession
        {
            public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken ct,
                OpenClawSystemInstructions? instructions = null)
            {
                Interlocked.Increment(ref owner.Starts);
                if (owner.FailStart) throw new OpenClawTransportException("openclaw_rpc_timeout");
                return Task.FromResult(new OpenClawAccepted(owner.runId));
            }
            public Task<OpenClawObservation> WaitAsync(string runId, string? turnId, CancellationToken ct)
            {
                Assert.Equal(owner.runId, runId);
                Interlocked.Increment(ref owner.Waits);
                var payload = owner.BadReceipt ? JsonSerializer.SerializeToElement(new { runId, status = "ok", terminalReceipt = new { runId = "different", turnId = "turn" } })
                    : owner.Terminal ? JsonSerializer.SerializeToElement(new { runId, status = "ok", terminalReceipt = new { runId, turnId = "different-turn-id" }, terminalReply = new { disposition = "visible", text = "fixed response" } })
                    : JsonSerializer.SerializeToElement(new { runId, status = "timeout" });
                return Task.FromResult(OpenClawProtocol.Observe(payload, runId, turnId, DateTimeOffset.UtcNow.AddSeconds(1)));
            }
            public ValueTask DisposeAsync() { Interlocked.Increment(ref owner.Disposed); return ValueTask.CompletedTask; }
        }
    }
    private sealed class LoseAcceptance(IOpenClawExecutionStore actual) : IOpenClawExecutionStore
    {
        public Task<OpenClawExecutionBinding?> FindAsync(Guid o, Guid c, Guid e, string k, CancellationToken ct) => actual.FindAsync(o, c, e, k, ct);
        public Task<bool> ClaimAsync(OpenClawExecutionBinding b, CancellationToken ct) => actual.ClaimAsync(b, ct);
        public Task AcceptAsync(OpenClawExecutionBinding b, string runId, CancellationToken ct) => throw new OpenClawTransportException("openclaw_store_unavailable");
        public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding b, OpenClawObservation o, CancellationToken ct) => actual.CompleteAsync(b, o, ct);
    }
    private sealed class ControlledClock : TimeProvider
    {
        private long ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance() => Interlocked.Add(ref ticks, TimeSpan.FromMinutes(2).Ticks);
    }
    private sealed class PreparationClockStore(IOpenClawExecutionStore actual, string phase, ControlledClock clock) : IOpenClawExecutionStore
    {
        public async Task<OpenClawExecutionBinding?> FindAsync(Guid owner, Guid connection, Guid execution, string key, CancellationToken ct)
        {
            var binding = await actual.FindAsync(owner, connection, execution, key, ct);
            if (binding is null && phase == "lookup") clock.Advance();
            return binding;
        }
        public async Task<bool> ClaimAsync(OpenClawExecutionBinding binding, CancellationToken ct)
        {
            var won = await actual.ClaimAsync(binding, ct);
            if (won && phase == "claim") clock.Advance();
            return won;
        }
        public Task AcceptAsync(OpenClawExecutionBinding b, string id, CancellationToken ct) => actual.AcceptAsync(b, id, ct);
        public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding b, OpenClawObservation o, CancellationToken ct) => actual.CompleteAsync(b, o, ct);
    }
}
