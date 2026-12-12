using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Api;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using AiControlCenter.Integrations.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class OpenClawOnboardingTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-oc-onboarding-" + Guid.NewGuid().ToString("N"));
    private readonly Handshakes transport = new();
    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.MigrateAsync();
    }
    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task ImportReconnectAndRestartRemainUnsupportedWithEncryptedVersionedCredentials()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        var request = Material(profile.ProfileRevision);
        var imported = await Management(provider).ImportAsync(c.OwnerUserId, c.Id, request, default);
        Assert.Equal(1, imported.CredentialVersion);
        Assert.True(imported.CredentialsMatchProfile);
        Assert.False(imported.SupportsStart);
        Assert.False(imported.VerifiedContract);
        AssertSafe(imported, request);
        await using var restarted = Services();
        var verified = await Management(restarted).VerifyStoredAsync(c.OwnerUserId, c.Id, default);
        Assert.Equal(imported, verified);
        var saved = Assert.Single(await Rows(restarted));
        Assert.Equal(profile.ProfileRevision, saved.ProfileRevision);
        Assert.False(JsonSerializer.Serialize(saved).Contains(request.DeviceToken, StringComparison.Ordinal));
        Assert.False(JsonSerializer.Serialize(saved).Contains(request.PrivateSeedBase64, StringComparison.Ordinal));
        Assert.Equal(2, transport.Connections);
        Assert.Equal(2, transport.Disposed);
        Assert.Equal(0, transport.Starts);
        Assert.Equal(0, transport.Waits);
        await using var scope = restarted.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(c.OwnerUserId, c.Id, AgentRuntimeKind.OpenClaw, default));
        var runtime = scope.ServiceProvider.GetRequiredService<OpenClawInternalRuntime>();
        var blocked = await runtime.StartAsync(c.Id, new(c.OwnerUserId, Guid.NewGuid(), 1, "fixture", "fixture", "fixture",
            "synthetic input", null, DateTimeOffset.UtcNow.AddMinutes(1), null, null, Guid.NewGuid()), default);
        Assert.Equal("openclaw_profile_dispatch_not_enabled", blocked.SafeErrorCode);
        Assert.Equal(2, transport.Connections);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawExecutionBinding>().ToArrayAsync());
    }

    [Theory]
    [InlineData("openclaw_rpc_rejected", 401)]
    [InlineData("openclaw_connection_unavailable", 503)]
    public async Task FailedReplacementPreservesPreviousCredentialAndDoesNotConsumeVersion(string failure, int status)
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        var before = JsonSerializer.Serialize(await Rows(provider));
        transport.FailureCode = failure;
        var request = Material(profile.ProfileRevision);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => Management(provider).ImportAsync(c.OwnerUserId, c.Id, request, default));
        Assert.Equal(status, error.StatusCode);
        AssertSafe(error, request);
        Assert.Equal(before, JsonSerializer.Serialize(await Rows(provider)));
        transport.FailureCode = null;
        Assert.Equal(1, (await Management(provider).VerifyStoredAsync(c.OwnerUserId, c.Id, default)).CredentialVersion);
        Assert.Equal(0, transport.Starts);
    }

    [Fact]
    public async Task SameProfilePutAfterJsonbRoundTripPreservesRevisionAndCurrentCredential()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        var before = JsonSerializer.Serialize(await Rows(provider));
        var same = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint, Profile(), profile.Version), default);
        Assert.Equal(profile.ProfileRevision, same.ProfileRevision);
        Assert.True(same.CredentialsMatchProfile);
        Assert.Equal(before, JsonSerializer.Serialize(await Rows(provider)));
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task ProfileChangedDuringHandshakeCannotActivateCandidateOrRewriteHistory()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        var before = JsonSerializer.Serialize(await Rows(provider));
        transport.Block = true;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var candidate = Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), watchdog.Token);
        await transport.Entered.Task.WaitAsync(watchdog.Token);
        await using var separate = Services();
        var changed = await Management(separate).SetProfileAsync(c.OwnerUserId, c.Id,
            new(c.Endpoint, Profile() with { AgentId = "other-prepared-agent" }, profile.Version), watchdog.Token);
        transport.Release.TrySetResult();
        Assert.Equal("openclaw_profile_changed", (await Assert.ThrowsAsync<OpenClawConnectionException>(() => candidate)).Code);
        Assert.Equal(profile.ProfileRevision + 1, changed.ProfileRevision);
        Assert.False(changed.CredentialsMatchProfile);
        Assert.Equal(before, JsonSerializer.Serialize(await Rows(provider)));
        var connections = transport.Connections;
        Assert.Equal("openclaw_credentials_require_import", (await Assert.ThrowsAsync<OpenClawConnectionException>(() =>
            Management(provider).VerifyStoredAsync(c.OwnerUserId, c.Id, default))).Code);
        Assert.Equal(connections, transport.Connections);
    }

    [Fact]
    public async Task ProfileChangesNeverRebindPreviousCredentialsOrTerminalExecution()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var terminal = new OpenClawExecutionBinding
        {
            OwnerUserId = c.OwnerUserId,
            RuntimeConnectionId = c.Id,
            ExecutionId = Guid.NewGuid(),
            IdempotencyKey = "historical",
            RequestHash = new string('a', 64),
            EndpointHash = new string('b', 64),
            CredentialVersion = 1,
            ClaimToken = Guid.NewGuid(),
            Status = "Terminal",
            UpstreamRunId = "historical-run",
            ReceiptTurnId = "historical-turn",
            ResultJson = JsonSerializer.Serialize(new AgentRuntimeStatusResult(AgentRuntimeExecutionState.Succeeded, "historical result", null, null, null)),
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Add(terminal); await db.SaveChangesAsync();
        await db.Entry(terminal).ReloadAsync();
        var history = JsonSerializer.Serialize(terminal);
        var original = JsonSerializer.Serialize(await Rows(provider));
        var changed = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint,
            Profile() with { AgentId = "other" }, profile.Version), default);
        var restored = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id,
            new(c.Endpoint, Profile(), changed.Version), default);
        Assert.Equal(profile.ProfileRevision + 2, restored.ProfileRevision);
        Assert.False(restored.CredentialsMatchProfile);
        Assert.Equal(original, JsonSerializer.Serialize(await Rows(provider)));
        Assert.Equal(history, JsonSerializer.Serialize(await db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync()));
        Assert.Equal(1, transport.Connections);
    }

    [Theory]
    [InlineData("http://gateway:18789")]
    [InlineData("https://not-allowed:18789")]
    [InlineData("https://gateway:18789/?query=not-allowed")]
    public async Task RejectedEndpointDoesNotMutateProfileOrOpenSocket(string endpoint)
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var before = await Configure(provider, c);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => Management(provider).SetProfileAsync(c.OwnerUserId, c.Id,
            new(endpoint, Profile(), before.Version), default));
        Assert.Equal("openclaw_endpoint_rejected", error.Code);
        Assert.Equal(before, await Management(provider).GetAsync(c.OwnerUserId, c.Id, default));
        Assert.Equal(0, transport.Connections);
    }

    [Fact]
    public async Task OwnerConnectionAndRuntimeIsolationAreCheckedBeforeHandshake()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var second = await Connection(provider, c.OwnerUserId);
        var profile = await Configure(provider, c);
        await Configure(provider, second);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        Assert.Null((await Management(provider).GetAsync(c.OwnerUserId, second.Id, default)).CredentialVersion);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Management(provider).ImportAsync(Guid.NewGuid(), c.Id, Material(profile.ProfileRevision), default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Management(provider).GetAsync(Guid.NewGuid(), c.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Management(provider).VerifyStoredAsync(Guid.NewGuid(), c.Id, default));
        var hermes = await Connection(provider, c.OwnerUserId, AgentRuntimeKind.Hermes);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Management(provider).GetAsync(c.OwnerUserId, hermes.Id, default));
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task MissingMigrationFailsClosedBeforeAnyHandshake()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.ExecuteSqlRawAsync(
            "ALTER TABLE integrations.openclaw_device_credentials DROP COLUMN \"ProfileRevision\"");
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => Management(provider).ImportAsync(
            c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default));
        Assert.Equal("openclaw_store_unavailable", error.Code);
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(0, transport.Connections);
    }

    [Fact]
    public async Task VerificationOwnDeadlineDoesNotPersistAndCallerCancellationIsNotTimeout()
    {
        await using var provider = Services(TimeSpan.FromSeconds(2));
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        transport.Block = true;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var timeout = Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), watchdog.Token);
        await transport.Entered.Task.WaitAsync(watchdog.Token);
        Assert.Equal("openclaw_verification_timeout", (await Assert.ThrowsAsync<OpenClawConnectionException>(() => timeout)).Code);
        Assert.False(watchdog.IsCancellationRequested);
        Assert.Empty(await Rows(provider));
        await using var callerProvider = Services();
        using var caller = new CancellationTokenSource();
        var cancelled = Management(callerProvider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), caller.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Empty(await Rows(provider));
    }

    [Theory]
    [InlineData("User", false, 403)]
    [InlineData("Admin", true, 404)]
    [InlineData("Developer", false, 200)]
    public async Task ApiUsesExistingManagementPolicyAndReturnsOnlyMetadata(string role, bool foreign, int expected)
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Configure(provider, c);
        var material = Material(profile.ProfileRevision);
        var logs = new CapturedLogs();
        await using var factory = new WebApplicationFactory<IntegrationsApiMarker>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.UseSetting("ConnectionStrings:IntegrationsDatabase", postgres.GetConnectionString())
                .UseSetting("Authentication:PublicKeyPath", TestJwtTokenFactory.PublicKeyPath)
                .UseSetting("DataProtection:KeysPath", directory)
                .UseSetting("InternalGrpc:ApiKey", "synthetic-openclaw-onboarding-internal-key")
                .UseSetting("AgentRuntimes:AllowedHosts:0", "gateway");
            builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IOpenClawSessionFactory>(transport)));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwtTokenFactory.Issue(
            foreign ? Guid.NewGuid() : c.OwnerUserId, role));
        using var profileResponse = await client.PutAsJsonAsync($"/v1/agent-runtimes/{c.Id}/openclaw-profile",
            new SetOpenClawProfileRequest(c.Endpoint, Profile(), profile.Version));
        Assert.Equal(expected, (int)profileResponse.StatusCode);
        using var response = await client.PostAsJsonAsync($"/v1/agent-runtimes/{c.Id}/openclaw-device-credentials", material);
        Assert.Equal(expected, (int)response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.False(body.Contains(material.PrivateSeedBase64, StringComparison.Ordinal));
        Assert.False(body.Contains(material.DeviceToken, StringComparison.Ordinal));
        Assert.False(new ImportOpenClawDeviceRequest(material.PrivateSeedBase64, material.DeviceToken, material.ProfileRevision)
            .ToString().Contains(material.DeviceToken, StringComparison.Ordinal));
        Assert.Equal(expected == 200 ? 1 : 0, transport.Connections);
        Assert.Equal(0, transport.Starts);
        Assert.True(logs.Messages.All(message => !message.Contains(material.PrivateSeedBase64, StringComparison.Ordinal)
            && !message.Contains(material.DeviceToken, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task UpgradePreservesLegacyCredentialsWithoutActivatingProfileOrExecution()
    {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var migrator = db.Database.GetService<IMigrator>();
        var c = await Connection(provider); // Current ORM seeds before nullable health columns are removed.
        await migrator.MigrateAsync("20261129195611_AddOpenClawInternalBindings");
        // Use raw SQL only for a pre-migration fixture whose model has no ProfileRevision column yet.
        var protector = scope.ServiceProvider.GetRequiredService<IProviderCredentialProtector>();
        var protectedMaterial = protector.ProtectRuntimeSecret("synthetic legacy protected data", new(AgentRuntimeKind.OpenClaw, c.OwnerUserId, c.Id, 1));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integrations.openclaw_device_credentials ("OwnerUserId", "RuntimeConnectionId", "CredentialVersion", "EndpointHash", "ProtectedMaterial", "CreatedAt")
            VALUES ({c.OwnerUserId}, {c.Id}, 1, {new string('a', 64)}, {protectedMaterial}, {DateTimeOffset.UtcNow})
            """);
        await migrator.MigrateAsync();
        var saved = Assert.Single(await Rows(provider));
        Assert.Null(saved.ProfileRevision);
        Assert.Equal(protectedMaterial, saved.ProtectedMaterial);
        Assert.Equal("synthetic legacy protected data", protector.UnprotectRuntimeSecret(saved.ProtectedMaterial,
            new(AgentRuntimeKind.OpenClaw, c.OwnerUserId, c.Id, 1)));
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(0, transport.Connections);
    }

    private ServiceProvider Services(TimeSpan? timeout = null)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:IntegrationsDatabase"] = postgres.GetConnectionString(),
            ["DataProtection:KeysPath"] = directory,
            ["AgentRuntimes:AllowedHosts:0"] = "gateway"
        }).Build());
        services.Replace(ServiceDescriptor.Singleton<IOpenClawSessionFactory>(transport));
        if (timeout is { } value) services.Replace(ServiceDescriptor.Singleton(new OpenClawOnboardingOptions { VerificationTimeout = value }));
        return services.BuildServiceProvider(validateScopes: true);
    }
    private static OpenClawConnectionManagement Management(ServiceProvider provider)
    {
        var protector = new ProviderCredentialProtector(provider.GetRequiredService<IDataProtectionProvider>());
        return new OpenClawConnectionManagement(provider.GetRequiredService<IServiceScopeFactory>(), new(new HashSet<string> { "gateway" }),
            protector, new(provider.GetRequiredService<IServiceScopeFactory>(), protector, new(new HashSet<string> { "gateway" })),
            provider.GetRequiredService<IOpenClawSessionFactory>(), TimeProvider.System, provider.GetRequiredService<OpenClawOnboardingOptions>());
    }
    private static OpenClawProfileConfiguration Profile() => new(OpenClawProfileConfiguration.Contract, 4, "main", "AdditionalSystemInstructions", "SystemTrust", null);
    private static ImportOpenClawDeviceCommand Material(int revision) => new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), revision);
    private static async Task<AgentRuntimeConnection> Connection(ServiceProvider provider, Guid? owner = null,
        AgentRuntimeKind runtime = AgentRuntimeKind.OpenClaw)
    {
        await using var scope = provider.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var id = Guid.NewGuid();
        var c = AgentRuntimeConnection.Create(id, owner ?? Guid.NewGuid(), runtime, "synthetic " + id.ToString("N"),
            "https://gateway:18789", null, null, "{}", DateTimeOffset.UtcNow);
        db.Add(c); await db.SaveChangesAsync(); return c;
    }
    private static Task<OpenClawProfileDto> Configure(ServiceProvider provider, AgentRuntimeConnection c) =>
        Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint, Profile(), c.Version), default);
    private static async Task<OpenClawDeviceCredential[]> Rows(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawDeviceCredential>()
            .AsNoTracking().OrderBy(x => x.CredentialVersion).ToArrayAsync();
    }
    private static void AssertSafe(object value, ImportOpenClawDeviceCommand material)
    {
        var text = value is OpenClawConnectionException error
            ? JsonSerializer.Serialize(new { error.Code, error.Message, error.StatusCode }) : JsonSerializer.Serialize(value);
        Assert.False(text.Contains(material.PrivateSeedBase64, StringComparison.Ordinal));
        Assert.False(text.Contains(material.DeviceToken, StringComparison.Ordinal));
    }
    private sealed class Handshakes : IOpenClawSessionFactory
    {
        internal int Connections, Starts, Waits, Disposed;
        internal string? FailureCode;
        internal bool Block;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken token)
        {
            Interlocked.Increment(ref Connections);
            Assert.True(material.DeviceTokenOnly);
            if (FailureCode is { } code) throw new OpenClawTransportException(code);
            if (Block) { Entered.TrySetResult(); await Release.Task.WaitAsync(token); }
            return new Session(this);
        }
        private sealed class Session(Handshakes owner) : IOpenClawSession
        {
            public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken token, OpenClawSystemInstructions? instructions = null)
            { owner.Starts++; throw new InvalidOperationException("Execution is forbidden in onboarding."); }
            public Task<OpenClawObservation> WaitAsync(string id, string? turn, CancellationToken token)
            { owner.Waits++; throw new InvalidOperationException("Polling is forbidden in onboarding."); }
            public ValueTask DisposeAsync() { owner.Disposed++; return ValueTask.CompletedTask; }
        }
    }
    private sealed class CapturedLogs : ILoggerProvider
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(this);
        public void Dispose() { }
        private sealed class Capture(CapturedLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            { owner.Messages.Enqueue(formatter(state, exception)); if (exception is not null) owner.Messages.Enqueue(exception.ToString()); }
        }
    }
}
