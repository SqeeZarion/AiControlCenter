using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Integrations.Api;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using AiControlCenter.Integrations.Infrastructure.Security;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

// Real isolated PostgreSQL and JWT/API/gRPC. Synthetic handshake/execution double; no model calls.
public sealed class OpenClawExecutionControlTests : IAsyncLifetime
{
    private const string PreviousMigration = "20261201224706_AddOpenClawCredentialProfileRevision";
    private const string GrantMigration = "20261202230806_AddOpenClawExecutionGrants";
    private const string WorkerKey = "synthetic-openclaw-approval-worker-key";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "aicc-oc-approval-" + Guid.NewGuid().ToString("N"));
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
    public async Task DefaultDenyEvenHealthyAndApprovalRequiresVerifiedProfileCredentials()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        var profile = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint, Profile(), c.Version), default);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var current = await db.AgentRuntimeConnections.SingleAsync();
        current.MarkHealth(AgentRuntimeConnectionStatus.Healthy, null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        Assert.Equal("openclaw_approval_required", (await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Code);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default));
        Assert.Equal("openclaw_approval_credentials_unavailable", error.Code);
        Assert.Empty(await db.Set<OpenClawExecutionGrant>().ToArrayAsync());
        Assert.Equal(0, transport.Connections);
        Assert.Equal(profile.ProfileRevision, current.ConfigurationRevision);
    }

    [Fact]
    public async Task GrantUsesPersistedVersionsSurvivesRestartAndIdenticalJsonbPut()
    {
        var c = default(AgentRuntimeConnection)!;
        OpenClawExecutionAccess approved;
        await using (var provider = Services())
        {
            c = await Configured(provider);
            approved = await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
            var profile = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
            Assert.Equal(profile.ProfileRevision, approved.ApprovedProfileRevision);
            Assert.Equal(profile.CredentialVersion, approved.ApprovedCredentialVersion);
            var same = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id,
                new(profile.Endpoint, profile.Configuration, profile.Version), default);
            Assert.Equal(profile.ProfileRevision, same.ProfileRevision);
            Assert.Equal(approved, await Control(provider).GetAsync(c.OwnerUserId, c.Id, default));
            Assert.Equal(approved, await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default));
        }
        await using var restarted = Services();
        Assert.True(approved.Approved);
        Assert.Equal(approved, await Control(restarted).GetAsync(c.OwnerUserId, c.Id, default));
        Assert.Equal(1, transport.Connections); // Import only; approval/inspection never handshake.
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("agent")]
    [InlineData("tls")]
    public async Task ProfileChangesAndChangingBackNeverReactivateGrant(string field)
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var original = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
        var configuration = field switch
        {
            "agent" => Profile() with { AgentId = "another-prepared-agent" },
            "tls" => Profile() with { TlsPolicy = "PinnedCertificate", TlsSha256 = new string('a', 64) },
            _ => Profile(),
        };
        var changed = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id,
            new(field == "endpoint" ? "https://gateway:18790" : c.Endpoint, configuration, original.Version), default);
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
        var restored = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id,
            new(c.Endpoint, Profile(), changed.Version), default);
        Assert.Equal(original.ProfileRevision + 2, restored.ProfileRevision);
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
        await Assert.ThrowsAsync<OpenClawConnectionException>(() => Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default));
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task CredentialReplacementRequiresNewApprovalAndFailedReplacementPreservesGrant()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        var approved = await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var profile = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
        transport.Reject = true;
        await Assert.ThrowsAsync<OpenClawConnectionException>(() => Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default));
        Assert.Equal(approved, await Control(provider).GetAsync(c.OwnerUserId, c.Id, default));
        transport.Reject = false;
        var replacement = await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        Assert.Equal(2, replacement.CredentialVersion);
        Assert.Equal("openclaw_approval_stale", (await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Code);
        var renewed = await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        Assert.True(renewed.Approved);
        Assert.Equal(2, renewed.ApprovedCredentialVersion);
    }

    [Fact]
    public async Task RevokePreservesCredentialAndTerminalExecutionHistory()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        db.Add(new OpenClawExecutionBinding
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
            UpstreamRunId = "synthetic-historical-run",
            ReceiptTurnId = "synthetic-historical-turn",
            ResultJson = "{\"result\":\"synthetic saved result\"}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        var beforeHistory = JsonSerializer.Serialize(await db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync());
        var beforeCredentials = JsonSerializer.Serialize(await db.Set<OpenClawDeviceCredential>().AsNoTracking().SingleAsync());
        var revoked = await Control(provider).SetAsync(c.OwnerUserId, c.Id, false, default);
        Assert.False(revoked.Approved);
        Assert.NotNull(revoked.RevokedAt);
        Assert.Equal(revoked, await Control(provider).GetAsync(c.OwnerUserId, c.Id, default));
        Assert.Equal(revoked, await Control(provider).SetAsync(c.OwnerUserId, c.Id, false, default));
        Assert.Equal(beforeHistory, JsonSerializer.Serialize(await db.Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync()));
        Assert.Equal(beforeCredentials, JsonSerializer.Serialize(await db.Set<OpenClawDeviceCredential>().AsNoTracking().SingleAsync()));
        Assert.Equal(1, (await Management(provider).VerifyStoredAsync(c.OwnerUserId, c.Id, default)).CredentialVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokedOrUndecryptableCredentialCannotKeepOrReceiveApproval(bool revoke)
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var row = await db.Set<OpenClawDeviceCredential>().SingleAsync();
        if (revoke) row.RevokedAt = DateTimeOffset.UtcNow;
        else row.ProtectedMaterial = "synthetic-invalid-protected-material";
        await db.SaveChangesAsync();
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default));
        Assert.Equal("openclaw_approval_credentials_unavailable", error.Code);
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task ConcurrentApprovalsUseOneCurrentGrantWithoutAnotherHandshake()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await using var independent = Services();
        var results = await Task.WhenAll(Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default),
            Control(independent).SetAsync(c.OwnerUserId, c.Id, true, default));
        Assert.True(results[0].Approved);
        Assert.Equal(results[0], results[1]);
        await using var scope = provider.CreateAsyncScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawExecutionGrant>().ToArrayAsync());
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task OwnerConnectionAndRuntimeIsolationAreNotReplacedByApproval()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        var second = await Connection(provider, c.OwnerUserId);
        var otherRuntime = await Connection(provider, c.OwnerUserId, AgentRuntimeKind.Hermes);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, second.Id, default)).Approved);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Control(provider).GetAsync(Guid.NewGuid(), c.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Control(provider).SetAsync(Guid.NewGuid(), c.Id, false, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Control(provider).SetAsync(c.OwnerUserId, otherRuntime.Id, true, default));
        Assert.True((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
    }

    [Theory]
    [InlineData("Developer", false, true, 403)]
    [InlineData("Developer", false, false, 403)]
    [InlineData("Admin", true, true, 404)]
    [InlineData("Admin", true, false, 404)]
    public async Task ApiRejectsDeveloperAndForeignAdmin(string role, bool foreign, bool enabled, int expected)
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await using var factory = Factory();
        using var client = Authorized(factory, foreign ? Guid.NewGuid() : c.OwnerUserId, role);
        using var response = await client.PutAsJsonAsync($"/v1/agent-runtimes/{c.Id}/openclaw-execution", new { enabled });
        Assert.Equal(expected, (int)response.StatusCode);
        if (foreign)
        {
            using var read = await client.GetAsync($"/v1/agent-runtimes/{c.Id}/openclaw-execution");
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        }
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task MissingEnabledIsRejectedOverHttpWithoutRevokingCurrentGrant()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await using var factory = Factory();
        using var client = Authorized(factory, c.OwnerUserId, "Admin");
        var path = $"/v1/agent-runtimes/{c.Id}/openclaw-execution";
        using var approvedResponse = await client.PutAsJsonAsync(path, new { enabled = true });
        Assert.Equal(HttpStatusCode.OK, approvedResponse.StatusCode);
        var before = (await approvedResponse.Content.ReadFromJsonAsync<OpenClawExecutionAccess>())!;
        Assert.True(before.Approved);
        using var beforeRead = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, beforeRead.StatusCode);
        Assert.Equal(before, await beforeRead.Content.ReadFromJsonAsync<OpenClawExecutionAccess>());
        var connections = transport.Connections;

        using var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var rejected = await client.PutAsync(path, body);
        using var afterRead = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, afterRead.StatusCode);
        var after = (await afterRead.Content.ReadFromJsonAsync<OpenClawExecutionAccess>())!;
        Assert.True(after.Approved,
            $"HTTP={(int)rejected.StatusCode}; approved {before.Approved}->{after.Approved}; " +
            $"ApprovedAt unchanged={before.ApprovedAt == after.ApprovedAt}; RevokedAt unchanged={before.RevokedAt == after.RevokedAt}");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(before, after); // Includes the same pinned versions, approval time and null revoke time.
        Assert.Equal(before.ApprovedAt, after.ApprovedAt);
        Assert.Equal(before.RevokedAt, after.RevokedAt);
        Assert.Equal(connections, transport.Connections);
        Assert.Equal(0, transport.Starts);
        Assert.Equal(0, transport.Waits);
    }

    [Fact]
    public async Task AdminApiUsesServerVersionsAndDoesNotExposeSecretsOrEnableProductionStart()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await using var factory = Factory();
        using var client = Authorized(factory, c.OwnerUserId, "Admin");
        using var forged = await client.PutAsJsonAsync($"/v1/agent-runtimes/{c.Id}/openclaw-execution",
            new { enabled = true, profileRevision = 999, credentialVersion = 999 });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using var response = await client.PutAsJsonAsync($"/v1/agent-runtimes/{c.Id}/openclaw-execution", new { enabled = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var access = await response.Content.ReadFromJsonAsync<OpenClawExecutionAccess>();
        Assert.True(access!.Approved);
        var profile = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
        Assert.Equal(profile.ProfileRevision, access.ApprovedProfileRevision);
        Assert.Equal(profile.CredentialVersion, access.ApprovedCredentialVersion);
        AssertSafe(await response.Content.ReadAsStringAsync());
        using var metadata = await client.GetAsync($"/v1/agent-runtimes/{c.Id}/openclaw-execution");
        Assert.Equal(access, await metadata.Content.ReadFromJsonAsync<OpenClawExecutionAccess>());
        var connections = transport.Connections;
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>();
        var dto = Assert.Single(await service.ListAsync(c.OwnerUserId, default));
        Assert.Equal(AgentRuntimeConnectionStatus.Unsupported, dto.Status);
        Assert.False(dto.Capabilities.SupportsStart);
        Assert.False(dto.Capabilities.VerifiedContract);
        Assert.False(dto.Capabilities.ControlledExecutionEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(c.OwnerUserId, c.Id, AgentRuntimeKind.OpenClaw, default));
        using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new GrpcChannelOptions { HttpHandler = factory.Server.CreateHandler() });
        var grpc = new AgentRuntimeExecution.AgentRuntimeExecutionClient(channel);
        var key = new Metadata { { "x-worker-api-key", WorkerKey } };
        Assert.False((await grpc.ValidateConnectionAsync(new() { OwnerUserId = c.OwnerUserId.ToString(), RuntimeConnectionId = c.Id.ToString(), RuntimeType = "OpenClaw" }, key)).Available);
        var error = await Assert.ThrowsAsync<RpcException>(() => grpc.StartAsync(new()
        {
            OwnerUserId = c.OwnerUserId.ToString(),
            RuntimeConnectionId = c.Id.ToString(),
            RuntimeType = "OpenClaw",
            RunId = Guid.NewGuid().ToString(),
            ExecutionId = Guid.NewGuid().ToString(),
            StepSequence = 1,
            DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"),
            Input = "synthetic blocked request",
            IdempotencyKey = "blocked",
        }, key).ResponseAsync);
        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Equal(connections, transport.Connections);
        Assert.Equal(0, transport.Starts);
        Assert.Equal(0, transport.Waits);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        Assert.Empty(await db.Set<OpenClawExecutionBinding>().ToArrayAsync());
        AssertSafe(JsonSerializer.Serialize(await db.Set<OpenClawExecutionGrant>().AsNoTracking().SingleAsync()));
        using var revoked = await client.PutAsJsonAsync($"/v1/agent-runtimes/{c.Id}/openclaw-execution", new { enabled = false });
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.False((await revoked.Content.ReadFromJsonAsync<OpenClawExecutionAccess>())!.Approved);
    }

    [Fact]
    public async Task ConcurrentProfileCommitWinsBeforeApprovalAndCannotApproveStaleCredentials()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var transaction = await db.Database.BeginTransactionAsync(watchdog.Token);
        var locked = await Lock(db, c, watchdog.Token);
        var blocker = await Pid(db, watchdog.Token);
        await using var separate = Services();
        var pending = Control(separate).SetAsync(c.OwnerUserId, c.Id, true, watchdog.Token);
        await WaitForLockWait(blocker, watchdog.Token); // Actual PostgreSQL overlap, not a timing assumption.
        locked.Replace(locked.DisplayName, locked.Endpoint, (Profile() with { AgentId = "changed-before-approval" }).ToJson(), null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(watchdog.Token);
        await transaction.CommitAsync(watchdog.Token);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => pending);
        Assert.Equal("openclaw_approval_credentials_unavailable", error.Code);
        Assert.Empty(await db.Set<OpenClawExecutionGrant>().ToArrayAsync(watchdog.Token));
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task LockTimeoutFailsClosedWithoutOverwritingExistingGrant()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        var before = await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(watchdog.Token);
        await Lock(db, c, watchdog.Token);
        var blocker = await Pid(db, watchdog.Token);
        var pending = Control(provider).SetAsync(c.OwnerUserId, c.Id, false, watchdog.Token);
        await WaitForLockWait(blocker, watchdog.Token);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => pending);
        Assert.Equal("openclaw_approval_store_unavailable", error.Code);
        Assert.Equal(503, error.StatusCode);
        Assert.False(watchdog.IsCancellationRequested);
        await transaction.RollbackAsync(watchdog.Token);
        Assert.Equal(before, await Control(provider).GetAsync(c.OwnerUserId, c.Id, watchdog.Token));
    }

    [Fact]
    public async Task ConcurrentCredentialRevocationIsObservedBeforeApprovalCanCommit()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(watchdog.Token);
        var row = await db.Set<OpenClawDeviceCredential>().FromSqlInterpolated($"""
            SELECT * FROM integrations.openclaw_device_credentials
            WHERE "OwnerUserId"={c.OwnerUserId} AND "RuntimeConnectionId"={c.Id} FOR NO KEY UPDATE
            """).SingleAsync(watchdog.Token);
        var blocker = await Pid(db, watchdog.Token);
        await using var separate = Services();
        var pending = Control(separate).SetAsync(c.OwnerUserId, c.Id, true, watchdog.Token);
        await WaitForLockWait(blocker, watchdog.Token);
        row.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(watchdog.Token);
        await transaction.CommitAsync(watchdog.Token);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => pending);
        Assert.Equal("openclaw_approval_credentials_unavailable", error.Code);
        Assert.Empty(await db.Set<OpenClawExecutionGrant>().ToArrayAsync(watchdog.Token));
        Assert.Equal(1, transport.Connections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingMigrationOrUnavailableStorageFailClosed(bool offline)
    {
        await using var provider = Services();
        var c = await Configured(provider);
        if (!offline)
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        }
        var unavailable = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Port = 1, Timeout = 1 }.ConnectionString;
        await using var check = Services(offline ? unavailable : null);
        var access = await Control(check).GetAsync(c.OwnerUserId, c.Id, default);
        Assert.False(access.Approved);
        Assert.Equal("openclaw_approval_store_unavailable", access.Code);
        var error = await Assert.ThrowsAsync<OpenClawConnectionException>(() => Control(check).SetAsync(c.OwnerUserId, c.Id, true, default));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(1, transport.Connections);
    }

    [Fact]
    public async Task UpgradePreservesConfirmedCredentialsAndDoesNotBackfillApproval()
    {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var c = await Configured(provider);
        // Seed with the current ORM, then establish the genuine previous schema before upgrading.
        await db.Database.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        var before = JsonSerializer.Serialize(await db.Set<OpenClawDeviceCredential>().AsNoTracking().SingleAsync());
        await db.Database.MigrateAsync();
        Assert.Contains(GrantMigration, await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(before, JsonSerializer.Serialize(await db.Set<OpenClawDeviceCredential>().AsNoTracking().SingleAsync()));
        Assert.Empty(await db.Set<OpenClawExecutionGrant>().ToArrayAsync());
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ControlledStartDefaultOffOrMissingGrantNeverConnectsOrCreatesBinding(bool enabled, bool approve)
    {
        await using var provider = Services(executionEnabled: enabled);
        var c = await Configured(provider);
        if (approve) await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var before = transport.Connections;
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var current = await db.AgentRuntimeConnections.AsNoTracking().SingleAsync();
        var adapter = scope.ServiceProvider.GetServices<IAgentRuntimeAdapter>().Single(x => x.RuntimeType == AgentRuntimeKind.OpenClaw);
        Assert.False((await adapter.GetCapabilitiesAsync(current, null, default)).SupportsStart);
        var result = await adapter.StartAsync(current, null, StartRequest(c), default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(before, transport.Connections);
        Assert.Equal(0, transport.Starts);
        Assert.Empty(await db.Set<OpenClawExecutionBinding>().ToArrayAsync());
    }

    [Theory]
    [InlineData("implicit")]
    [InlineData("replace")]
    [InlineData("model")]
    [InlineData("tools")]
    public async Task ControlledStartRejectsUnsupportedInstructionsAndOverridesBeforeAdmission(string scenario)
    {
        await using var provider = Services(executionEnabled: true);
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var request = StartRequest(c) with
        {
            SystemPrompt = scenario is "implicit" or "replace" ? "synthetic instructions" : null,
            SystemInstructionMode = scenario == "replace" ? "ReplaceSystemPrompt" : null,
            ModelRoutesJson = scenario == "model" ? "[{\"modelId\":\"arbitrary\"}]" : "[]",
            ToolPolicyJson = scenario == "tools" ? "[\"text.length\"]" : "[]",
        };
        var before = transport.Connections;
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var current = await db.AgentRuntimeConnections.AsNoTracking().SingleAsync();
        var adapter = scope.ServiceProvider.GetServices<IAgentRuntimeAdapter>().Single(x => x.RuntimeType == AgentRuntimeKind.OpenClaw);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, (await adapter.StartAsync(current, null, request, default)).DispatchEvidence);
        Assert.Equal(before, transport.Connections);
        Assert.Empty(await db.Set<OpenClawExecutionBinding>().ToArrayAsync());
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("connection")]
    [InlineData("profile")]
    [InlineData("credentials")]
    public async Task ControlledStartCannotUseForeignOrStaleGrant(string scenario)
    {
        await using var provider = Services(executionEnabled: true);
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var profile = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
        if (scenario == "profile")
            await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id,
                new(c.Endpoint, Profile() with { AgentId = "changed-after-grant" }, profile.Version), default);
        if (scenario == "credentials")
            await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        var request = StartRequest(c) with { OwnerUserId = scenario == "owner" ? Guid.NewGuid() : c.OwnerUserId };
        var connectionId = scenario == "connection" ? Guid.NewGuid() : c.Id;
        var before = transport.Connections;
        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<OpenClawInternalRuntime>()
            .StartControlledAsync(connectionId, request, new(OpenClawSystemInstructionMode.None, ProfileAgentId: "main"), default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(before, transport.Connections);
        Assert.Equal(0, transport.Starts);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawExecutionBinding>().ToArrayAsync());
    }

    [Fact]
    public async Task ControlledAcceptedRunCanBeObservedAfterGrantRevokeWithoutSecondAgent()
    {
        await using var provider = Services(executionEnabled: true);
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        transport.AllowExecution = true;
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>();
        await service.ValidateAsync(c.OwnerUserId, c.Id, default);
        var selected = await service.ResolveAsync(c.OwnerUserId, c.Id, AgentRuntimeKind.OpenClaw, default);
        var capabilities = await selected.Adapter.GetCapabilitiesAsync(selected.Connection, null, default);
        Assert.True(capabilities.ControlledExecutionEnabled);
        Assert.False(capabilities.VerifiedContract);
        var request = StartRequest(c) with { SystemInstructionMode = "AdditionalSystemInstructions", SystemPrompt = "synthetic additive instruction" };
        var accepted = await selected.Adapter.StartAsync(selected.Connection, null, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Submitted, accepted.State);
        Assert.Equal("main", transport.ProfileAgentId);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, false, default);
        var recovery = scope.ServiceProvider.GetRequiredService<IOpenClawExecutionRecovery>();
        var identity = new OpenClawRecoveryIdentity(c.OwnerUserId, c.Id, request.ExecutionId!.Value, AgentRuntimeKind.OpenClaw);
        Assert.Equal(accepted.ExternalExecutionId, (await recovery.ReadAsync(identity, default)).ExternalExecutionId);
        var terminal = await recovery.ObserveAsync(identity, accepted.ExternalExecutionId!, default);
        Assert.Equal(AgentRuntimeExecutionState.Succeeded, terminal.State);
        Assert.Equal("synthetic controlled result", terminal.Output);
        Assert.Equal(1, transport.Starts);
        var denied = await selected.Adapter.StartAsync(selected.Connection, null, StartRequest(c), default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, denied.DispatchEvidence);
        Assert.Equal(1, transport.Starts);
    }

    [Fact]
    public async Task QueuedStartAfterCommittedRevokeCannotBeAdmitted()
    {
        await using var provider = Services(executionEnabled: true);
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var current = await db.AgentRuntimeConnections.AsNoTracking().SingleAsync();
        var adapter = scope.ServiceProvider.GetServices<IAgentRuntimeAdapter>().Single(x => x.RuntimeType == AgentRuntimeKind.OpenClaw);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Task.Run(async () => { held.SetResult(); await release.Task; return await adapter.StartAsync(current, null, StartRequest(c), default); });
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, false, default);
        var before = transport.Connections;
        release.SetResult();
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, (await pending).DispatchEvidence);
        Assert.Equal(before, transport.Connections);
        Assert.Empty(await db.Set<OpenClawExecutionBinding>().ToArrayAsync());
    }

    private static AgentRuntimeStartRequest StartRequest(AgentRuntimeConnection c) => new(c.OwnerUserId, Guid.NewGuid(), 1,
        "controlled-operation", "controlled-correlation", Guid.NewGuid().ToString("N"), "synthetic input", null,
        DateTimeOffset.UtcNow.AddMinutes(1), null, null, Guid.NewGuid(), ModelRoutesJson: "[]", ToolPolicyJson: "[]");

    [Fact]
    public async Task GatewayHealthIsIndependentOfGrantDefaultOffAndListNeverReconnects()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var grant = await Control(provider).GetAsync(c.OwnerUserId, c.Id, default);
        var healthy = await ValidateGateway(provider, c);
        Assert.Equal("Available", healthy.GatewayAvailability!.State);
        Assert.False(healthy.Capabilities.SupportsStart);
        Assert.False(healthy.Capabilities.ControlledExecutionEnabled);
        Assert.False(healthy.Capabilities.VerifiedContract);
        AssertSafe(JsonSerializer.Serialize(healthy));
        var handshakes = transport.Connections;
        await using (var scope = provider.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>();
            Assert.Equal("Available", Assert.Single(await service.ListAsync(c.OwnerUserId, default)).GatewayAvailability!.State);
            Assert.Equal("Available", Assert.Single(await service.GetCatalogAsync(c.OwnerUserId, default),
                x => x.RuntimeType == AgentRuntimeKind.OpenClaw).GatewayAvailability!.State);
        }
        Assert.Equal(handshakes, transport.Connections);
        transport.Reject = true;
        var unavailable = await ValidateGateway(provider, c);
        Assert.Equal("Unavailable", unavailable.GatewayAvailability!.State);
        Assert.Equal(grant, await Control(provider).GetAsync(c.OwnerUserId, c.Id, default));
        Assert.Equal(0, transport.Starts);
        Assert.Equal(0, transport.Waits);
        await using var dbScope = provider.CreateAsyncScope();
        Assert.Empty(await dbScope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawExecutionBinding>().ToArrayAsync());
    }

    [Fact]
    public async Task GatewayHealthWithoutGrantDoesNotIssueOneAndMissingCredentialsAreNotChecked()
    {
        await using var provider = Services();
        var c = await Connection(provider);
        await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint, Profile(), c.Version), default);
        var before = transport.Connections;
        Assert.Equal("NotChecked", (await ValidateGateway(provider, c)).GatewayAvailability!.State);
        Assert.Equal(before, transport.Connections);
        var profile = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        Assert.Equal("Available", (await ValidateGateway(provider, c)).GatewayAvailability!.State);
        Assert.False((await Control(provider).GetAsync(c.OwnerUserId, c.Id, default)).Approved);
        Assert.Equal(0, transport.Starts);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("credentials")]
    [InlineData("credential-revoke")]
    public async Task ChangedProfileOrCredentialsMaskPreviousGatewayHealth(string changed)
    {
        await using var provider = Services();
        var c = await Configured(provider);
        Assert.Equal("Available", (await ValidateGateway(provider, c)).GatewayAvailability!.State);
        var p = await Management(provider).GetAsync(c.OwnerUserId, c.Id, default);
        if (changed == "profile")
            await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint, Profile() with { AgentId = "changed" }, p.Version), default);
        else if (changed == "credentials")
            await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(p.ProfileRevision), default);
        else
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OpenClawCredentialStore>().RevokeAsync(c.OwnerUserId, c.Id, p.CredentialVersion!.Value, default);
        }
        var count = transport.Connections;
        await using var read = provider.CreateAsyncScope();
        var dto = Assert.Single(await read.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>().ListAsync(c.OwnerUserId, default));
        Assert.Equal("NotChecked", dto.GatewayAvailability!.State);
        Assert.Null(dto.GatewayAvailability.CheckedAt);
        Assert.Equal(count, transport.Connections);
    }

    [Fact]
    public async Task GatewayHealthOwnDeadlineCancelsHungHandshakeWithoutChangingGrant()
    {
        await using var provider = Services(healthTimeout: TimeSpan.FromMilliseconds(250));
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        var grant = await Control(provider).GetAsync(c.OwnerUserId, c.Id, default);
        transport.Block = true;
        var check = ValidateGateway(provider, c);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dto = await check.WaitAsync(TimeSpan.FromSeconds(5)); // Watchdog is NOT the inspection cancellation token.
        Assert.Equal("Unavailable", dto.GatewayAvailability!.State);
        Assert.Equal("openclaw_gateway_timeout", dto.GatewayAvailability.Code);
        Assert.Equal(grant, await Control(provider).GetAsync(c.OwnerUserId, c.Id, default));
        Assert.Equal(0, transport.Starts);
        Assert.Equal(0, transport.Waits);
    }

    private static async Task<AgentRuntimeConnectionDto> ValidateGateway(ServiceProvider provider, AgentRuntimeConnection connection)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>().ValidateAsync(connection.OwnerUserId, connection.Id, default);
    }

    [Fact]
    public async Task CallerCancellationDoesNotBecomeGatewayTimeoutOrPersistAProbe()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        transport.Block = true;
        using var caller = new CancellationTokenSource();
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>();
        var check = service.ValidateAsync(c.OwnerUserId, c.Id, caller.Token);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        await using var read = provider.CreateAsyncScope();
        var dto = Assert.Single(await read.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>().ListAsync(c.OwnerUserId, default));
        Assert.Equal("NotChecked", dto.GatewayAvailability!.State);
        Assert.Equal(0, transport.Starts);
        Assert.Equal(0, transport.Waits);
    }

    [Fact]
    public async Task HealthMigrationPreservesExistingGrantButDoesNotTrustLegacyHealthyMetadata()
    {
        await using var provider = Services();
        var c = await Configured(provider);
        await Control(provider).SetAsync(c.OwnerUserId, c.Id, true, default);
        Assert.Equal("Available", (await ValidateGateway(provider, c)).GatewayAvailability!.State);
        var grant = await Control(provider).GetAsync(c.OwnerUserId, c.Id, default);
        var calls = transport.Connections;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await db.Database.GetService<IMigrator>().MigrateAsync(GrantMigration);
            await db.Database.MigrateAsync();
            Assert.Null((await db.AgentRuntimeConnections.AsNoTracking().SingleAsync()).GatewayHealthCredentialVersion);
        }
        await using var read = provider.CreateAsyncScope();
        var dto = Assert.Single(await read.ServiceProvider.GetRequiredService<AgentRuntimeConnectionService>().ListAsync(c.OwnerUserId, default));
        Assert.Equal("NotChecked", dto.GatewayAvailability!.State);
        Assert.Null(dto.GatewayAvailability.CheckedAt);
        Assert.Equal(grant, await Control(provider).GetAsync(c.OwnerUserId, c.Id, default));
        Assert.Equal(calls, transport.Connections);
    }

    private ServiceProvider Services(string? connectionString = null, bool executionEnabled = false, TimeSpan? healthTimeout = null)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:IntegrationsDatabase"] = connectionString ?? postgres.GetConnectionString(),
            ["DataProtection:KeysPath"] = directory,
            ["AgentRuntimes:AllowedHosts:0"] = "gateway",
            ["AgentRuntimes:OpenClawExecution:Enabled"] = executionEnabled.ToString(),
        }).Build());
        services.Replace(ServiceDescriptor.Singleton<IOpenClawSessionFactory>(transport));
        if (healthTimeout is not null) services.Replace(ServiceDescriptor.Singleton(new OpenClawGatewayHealthOptions { Timeout = healthTimeout.Value }));
        return services.BuildServiceProvider(validateScopes: true);
    }
    private WebApplicationFactory<IntegrationsApiMarker> Factory() => new WebApplicationFactory<IntegrationsApiMarker>().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("ConnectionStrings:IntegrationsDatabase", postgres.GetConnectionString())
            .UseSetting("Authentication:PublicKeyPath", TestJwtTokenFactory.PublicKeyPath)
            .UseSetting("DataProtection:KeysPath", directory).UseSetting("InternalGrpc:ApiKey", WorkerKey)
            .UseSetting("AgentRuntimes:AllowedHosts:0", "gateway");
        builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IOpenClawSessionFactory>(transport)));
    });
    private static HttpClient Authorized(WebApplicationFactory<IntegrationsApiMarker> factory, Guid owner, string role)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwtTokenFactory.Issue(owner, role));
        return client;
    }
    private static PostgresOpenClawExecutionControl Control(ServiceProvider provider) => new(
        provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<AgentRuntimeEndpointPolicy>(),
        Protector(provider), TimeProvider.System);
    private static OpenClawConnectionManagement Management(ServiceProvider provider) => new(
        provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<AgentRuntimeEndpointPolicy>(),
        Protector(provider), new(provider.GetRequiredService<IServiceScopeFactory>(),
            Protector(provider), provider.GetRequiredService<AgentRuntimeEndpointPolicy>()),
        provider.GetRequiredService<IOpenClawSessionFactory>(), TimeProvider.System, new());
    private static ProviderCredentialProtector Protector(ServiceProvider provider) => new(
        provider.GetRequiredService<IDataProtectionProvider>());
    private static OpenClawProfileConfiguration Profile() => new(OpenClawProfileConfiguration.Contract, 4, "main", "AdditionalSystemInstructions", "SystemTrust", null);
    private static ImportOpenClawDeviceCommand Material(int revision) => new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), revision);
    private static async Task<AgentRuntimeConnection> Configured(ServiceProvider provider)
    {
        var c = await Connection(provider);
        var profile = await Management(provider).SetProfileAsync(c.OwnerUserId, c.Id, new(c.Endpoint, Profile(), c.Version), default);
        await Management(provider).ImportAsync(c.OwnerUserId, c.Id, Material(profile.ProfileRevision), default);
        return c;
    }
    private static async Task<AgentRuntimeConnection> Connection(ServiceProvider provider, Guid? owner = null, AgentRuntimeKind runtime = AgentRuntimeKind.OpenClaw)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var id = Guid.NewGuid();
        var c = AgentRuntimeConnection.Create(id, owner ?? Guid.NewGuid(), runtime, "synthetic " + id.ToString("N"), "https://gateway:18789", null, null, "{}", DateTimeOffset.UtcNow);
        db.Add(c); await db.SaveChangesAsync(); return c;
    }
    private static Task<AgentRuntimeConnection> Lock(IntegrationsDbContext db, AgentRuntimeConnection c, CancellationToken ct) =>
        db.AgentRuntimeConnections.FromSqlInterpolated($"SELECT *, xmin FROM integrations.agent_runtime_connections WHERE id={c.Id} FOR NO KEY UPDATE").SingleAsync(ct);
    private static async Task<int> Pid(IntegrationsDbContext db, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", connection, (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction());
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }
    private async Task WaitForLockWait(int blocker, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString()); await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid)) AND wait_event_type='Lock')", connection);
        command.Parameters.AddWithValue("pid", blocker);
        while (!(bool)(await command.ExecuteScalarAsync(ct))!) await Task.Delay(10, ct);
    }
    private void AssertSafe(string value)
    {
        Assert.False(value.Contains(transport.LastMaterial!.PrivateSeedBase64, StringComparison.Ordinal));
        Assert.False(value.Contains(transport.LastMaterial.DeviceToken, StringComparison.Ordinal));
        Assert.DoesNotContain("protectedMaterial", value, StringComparison.OrdinalIgnoreCase);
    }
    private sealed class Handshakes : IOpenClawSessionFactory
    {
        internal bool Block;
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Connections, Starts, Waits;
        internal bool Reject;
        internal bool AllowExecution;
        internal string? ProfileAgentId;
        internal OpenClawPairedMaterial? LastMaterial;
        public async Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken ct)
        {
            Connections++; LastMaterial = material;
            Assert.True(material.DeviceTokenOnly);
            if (Reject) throw new OpenClawTransportException("openclaw_rpc_rejected");
            if (Block) { Entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            return new Session(this);
        }
        private sealed class Session(Handshakes owner) : IOpenClawSession
        {
            public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken ct, OpenClawSystemInstructions? instructions = null)
            {
                owner.Starts++;
                if (!owner.AllowExecution) throw new InvalidOperationException("Approval must never start an execution.");
                owner.ProfileAgentId = instructions?.ProfileAgentId;
                return Task.FromResult(new OpenClawAccepted("synthetic-controlled-upstream"));
            }
            public Task<OpenClawObservation> WaitAsync(string runId, string? turnId, CancellationToken ct)
            {
                owner.Waits++;
                if (!owner.AllowExecution) throw new InvalidOperationException("Approval must never poll an execution.");
                return Task.FromResult(new OpenClawObservation(new(AgentRuntimeExecutionState.Succeeded, "synthetic controlled result", null, null, null), "synthetic-turn"));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
