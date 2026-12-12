using System.Net;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Contracts.V1;
using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Integrations.Api;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using AiControlCenter.Orchestrator.Api;
using AiControlCenter.Orchestrator.Api.Grpc;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using AiControlCenter.Worker.Service;
using AiControlCenter.Worker.Service.Messaging;
using Grpc.Core;
using Grpc.Net.Client;
using MassTransit;
using MassTransit.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

// Internal recovery contract test, NOT a Gateway/Worker deployment E2E. Only the first
// Start is bridged to the internal foundation: the public OpenClaw Start gate stays closed.
// Reads/observations and Run progress use the real authenticated HTTP/2 gRPC services,
// real PostgreSQL persistence and the real Worker consumer. WSS is a test double.
public sealed class OpenClawWorkerRecoveryTests : IAsyncLifetime
{
    private const string WorkerKey = "synthetic-openclaw-recovery-worker-key";
    private const string Output = "OPENCLAW_INTERNAL_RECOVERY_OK";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly Sessions sessions = new();
    private readonly ProgressEvents events = new();
    private WebApplication app = null!;
    private GrpcChannel channel = null!;
    private string keysDirectory = null!;
    private AgentRuntimeConnection connection = null!;
    private AgentRuntimeExecution.AgentRuntimeExecutionClient Client => new(channel);
    private static Metadata Headers() => new() { { "x-worker-api-key", WorkerKey } };

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        keysDirectory = Path.Combine(Path.GetTempPath(), "aicc-oc-recovery-" + Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear(); // This isolated host must not inherit application Kestrel ports.
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.Configuration[WebHostDefaults.ServerUrlsKey] = string.Empty;
        builder.Configuration["ConnectionStrings:IntegrationsDatabase"] = postgres.GetConnectionString();
        builder.Configuration["ConnectionStrings:OrchestratorDatabase"] = postgres.GetConnectionString();
        builder.Configuration["DataProtection:KeysPath"] = keysDirectory;
        builder.Configuration["AgentRuntimes:AllowedHosts:0"] = "gateway";
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddIntegrationsInfrastructure(builder.Configuration);
        builder.Services.AddOrchestratorInfrastructure(builder.Configuration);
        builder.Services.Replace(ServiceDescriptor.Singleton<IOpenClawSessionFactory>(sessions));
        builder.Services.AddSingleton<IOptions<InternalGrpcOptions>>(Options.Create(new InternalGrpcOptions { ApiKey = WorkerKey }));
        builder.Services.AddSingleton<IOptions<WorkerGrpcOptions>>(Options.Create(new WorkerGrpcOptions { ApiKey = WorkerKey }));
        builder.Services.AddSingleton<IRunTransport>(events);
        builder.Services.AddScoped<AgentRunApplicationService>(p => new(
            p.GetRequiredService<IAgentRunRepository>(), p.GetRequiredService<IOrchestratorUnitOfWork>(),
            null!, null!, p.GetRequiredService<IRunTransport>(), TimeProvider.System, null!, null!));
        builder.Services.AddScoped<ExternalExecutionApplicationService>(p => new(
            p.GetRequiredService<IAgentRunRepository>(), p.GetRequiredService<IExternalExecutionRepository>(),
            p.GetRequiredService<IOrchestratorUnitOfWork>(), TimeProvider.System, null!));
        app = builder.Build();
        app.MapGrpcService<AgentRuntimeExecutionGrpcService>();
        app.MapGrpcService<RunProgressGrpcService>();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            await db.Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.MigrateAsync();
            connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw,
                "recovery fixture", "https://gateway:18789", null, null, "{}", DateTimeOffset.UtcNow);
            db.Add(connection);
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<OpenClawCredentialStore>().ImportPairedAsync(
                connection.OwnerUserId, connection.Id, 1, new()
                {
                    PrivateSeedBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                    DeviceToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                }, default);
        }
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { UseProxy = false },
        });
    }

    public async Task DisposeAsync()
    {
        channel?.Dispose();
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
        await postgres.DisposeAsync();
        // The ephemeral protection directory contains only test keys; leave it outside Git.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostStartReplyAfterAcceptedCommitRecoversSameRunAndAppliesResultOnce(bool terminalBeforeRedelivery)
    {
        var job = await SeedRun();
        var loss = new LostReply(channel.CreateCallInvoker(), app.Services, connection, "accepted");
        await using var worker = Worker(loss);
        var harness = worker.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(job);
            var accepted = await loss.Committed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("Accepted", accepted.Status); // Read from a NEW scope after Start returned.
            Assert.Equal(sessions.UpstreamId, accepted.UpstreamRunId);
            var before = await History(job.RunId);
            Assert.Equal(ExternalExecutionStatus.Dispatching, before.External.Status);
            Assert.Null(before.External.ExternalExecutionId); // Worker has NOT received the reply.
            Assert.Equal(AgentRunStatus.Running, before.Run.Status);
            Assert.Equal(RunStepStatus.Running, Assert.Single(before.Run.Steps).Status);
            sessions.BeforeWait = async () =>
            {
                var observed = await History(job.RunId);
                Assert.Equal(sessions.UpstreamId, observed.External.ExternalExecutionId);
            };
            if (terminalBeforeRedelivery)
            {
                sessions.BeforeWait = null;
                await using var scope = app.Services.CreateAsyncScope();
                var terminal = await scope.ServiceProvider.GetRequiredService<OpenClawInternalRuntime>()
                    .ObserveAsync(connection.OwnerUserId, connection.Id, accepted.ExecutionId, default);
                Assert.Equal(AgentRuntimeExecutionState.Succeeded, terminal.State);
            }
            loss.DropReply.TrySetResult();
            Assert.True(await harness.Published.Any<Fault<ExecuteAiAgentRunV1>>());
            Assert.Equal(AgentRunStatus.Running, (await History(job.RunId)).Run.Status);

            // Test republishing of the SAME logical job, not AMQP nack/requeue or Resume.
            await harness.Bus.Publish(job);
            await loss.TerminalReply.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var after = await History(job.RunId);
            Assert.Equal(AgentRunStatus.Succeeded, after.Run.Status);
            Assert.Equal(RunStepStatus.Succeeded, Assert.Single(after.Run.Steps).Status);
            Assert.Equal(ExternalExecutionStatus.Succeeded, after.External.Status);
            Assert.Equal(sessions.UpstreamId, after.External.ExternalExecutionId);
            Assert.Equal(Output, after.Run.Result);
            Assert.Equal(Output, after.External.Result);
            Assert.NotNull(after.Run.CompletedAt);
            Assert.NotNull(Assert.Single(after.Run.Steps).CompletedAt);
            Assert.Equal(1, loss.Starts);
            Assert.Equal(1, loss.Reads);
            Assert.Equal(terminalBeforeRedelivery ? 0 : 1, loss.Observations);
            Assert.Equal(1, sessions.Starts);
            Assert.Equal(1, sessions.Waits);
            Assert.Equal(1, events.TerminalApplications);
            var terminalHistory = JsonSerializer.Serialize(new { after.Run, after.External });
            await harness.Bus.Publish(job);
            // Third Begin response is observed AFTER the production service reads terminal state.
            await loss.ThirdBegin.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var replayed = await History(job.RunId);
            Assert.Equal(terminalHistory, JsonSerializer.Serialize(new { replayed.Run, replayed.External }));
            Assert.Equal(1, loss.Starts);
            Assert.Equal(1, loss.Reads);
            Assert.Equal(1, sessions.Starts);
            Assert.Equal(1, events.TerminalApplications);
            await using var finalScope = app.Services.CreateAsyncScope();
            Assert.Equal(1, await finalScope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                .Set<OpenClawExecutionBinding>().CountAsync());
            Assert.Equal(1, await finalScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>()
                .ExternalExecutions.CountAsync());
        }
        finally { loss.DropReply.TrySetResult(); await harness.Stop(); }
    }

    [Theory]
    [InlineData("unknown", "openclaw_outcome_unknown")]
    [InlineData("missing", "openclaw_binding_not_found")]
    [InlineData("unavailable", "openclaw_recovery_store_unavailable")]
    public async Task RedeliveryWithUnprovableHistoryFailsClosedAndNeverRepeatsStart(string mode, string code)
    {
        var job = await SeedRun();
        var loss = new LostReply(channel.CreateCallInvoker(), app.Services, connection, mode);
        await using var worker = Worker(loss);
        var harness = worker.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(job);
            await loss.Committed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (mode == "unavailable")
            {
                await using var scope = app.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Database
                    .ExecuteSqlRawAsync("DROP TABLE integrations.openclaw_execution_bindings");
            }
            loss.DropReply.TrySetResult();
            Assert.True(await harness.Published.Any<Fault<ExecuteAiAgentRunV1>>());
            await harness.Bus.Publish(job);
            await loss.TerminalReply.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var saved = await History(job.RunId);
            Assert.Equal(AgentRunStatus.Failed, saved.Run.Status);
            Assert.Equal(RunStepStatus.Failed, Assert.Single(saved.Run.Steps).Status);
            Assert.Equal(ExternalExecutionStatus.Ambiguous, saved.External.Status);
            Assert.Equal(ExternalDispatchState.OutcomeUnknown, saved.External.DispatchState);
            Assert.Equal(code, saved.External.SafeErrorCode);
            Assert.Null(saved.External.ExternalExecutionId);
            Assert.Null(saved.Run.Result);
            Assert.Equal(1, loss.Starts);
            Assert.Equal(1, loss.Reads);
            Assert.Equal(0, sessions.Starts);
            Assert.Equal(0, sessions.Waits);
            Assert.Equal(0, sessions.Connections);
            Assert.Equal(1, events.TerminalApplications);
        }
        finally { loss.DropReply.TrySetResult(); await harness.Stop(); }
    }

    [Fact]
    public async Task StorageOnlyReadRequiresInternalAuthorizationAndExactIdentityWithoutTransportOrDisclosure()
    {
        var request = StartRequest();
        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OpenClawInternalRuntime>().StartAsync(connection.Id, request, default);
        var read = ReadRequest(request.ExecutionId!.Value);
        var noKey = await Assert.ThrowsAsync<RpcException>(() => Client.ReadPersistedExecutionAsync(read).ResponseAsync);
        Assert.Equal(StatusCode.Unauthenticated, noKey.StatusCode);
        var wrongKey = await Assert.ThrowsAsync<RpcException>(() => Client.ReadPersistedExecutionAsync(read,
            new Metadata { { "x-worker-api-key", "synthetic-wrong-key" } }).ResponseAsync);
        Assert.Equal(StatusCode.Unauthenticated, wrongKey.StatusCode);
        foreach (var mismatch in new[] { "owner", "connection", "execution", "runtime" })
        {
            var forged = read.Clone();
            switch (mismatch)
            {
                case "owner": forged.OwnerUserId = Guid.NewGuid().ToString(); break;
                case "connection": forged.RuntimeConnectionId = Guid.NewGuid().ToString(); break;
                case "execution": forged.ExecutionId = Guid.NewGuid().ToString(); break;
                default: forged.RuntimeType = "Hermes"; break;
            }
            var denied = await Client.ReadPersistedExecutionAsync(forged, Headers());
            Assert.Equal("Ambiguous", denied.State);
            Assert.Equal("openclaw_binding_not_found", denied.SafeErrorCode);
            Assert.Empty(denied.ExternalExecutionId);
            Assert.Empty(denied.Output);
        }
        var saved = await Client.ReadPersistedExecutionAsync(read, Headers());
        Assert.Equal("Submitted", saved.State);
        Assert.Equal(sessions.UpstreamId, saved.ExternalExecutionId);
        Assert.Empty(saved.Output);
        Assert.DoesNotContain(request.Input, saved.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, sessions.Connections);
        Assert.Equal(1, sessions.Starts);
        Assert.Equal(0, sessions.Waits);
        var wrongUpstream = await Client.GetStatusAsync(new()
        {
            OwnerUserId = read.OwnerUserId,
            RuntimeConnectionId = read.RuntimeConnectionId,
            RuntimeType = read.RuntimeType,
            ExecutionId = read.ExecutionId,
            ExternalExecutionId = "another-upstream",
        }, Headers());
        Assert.Equal("openclaw_recovery_id_conflict", wrongUpstream.SafeErrorCode);
        Assert.Empty(wrongUpstream.ExternalExecutionId);
        Assert.Equal(1, sessions.Connections);
        Assert.Equal(0, sessions.Waits);
        await using var verify = app.Services.CreateAsyncScope();
        Assert.Equal(1, await verify.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<OpenClawExecutionBinding>().CountAsync());
    }

    [Fact]
    public async Task PublicStartAndConnectionSelectionRemainUnsupportedEvenWithPairedCredentials()
    {
        var available = await Client.ValidateConnectionAsync(new()
        {
            OwnerUserId = connection.OwnerUserId.ToString(),
            RuntimeConnectionId = connection.Id.ToString(),
            RuntimeType = "OpenClaw",
        }, Headers());
        Assert.False(available.Available);
        var rejected = await Assert.ThrowsAsync<RpcException>(() => Client.StartAsync(new()
        {
            OwnerUserId = connection.OwnerUserId.ToString(),
            RuntimeConnectionId = connection.Id.ToString(),
            RuntimeType = "OpenClaw",
            RunId = Guid.NewGuid().ToString(),
            ExecutionId = Guid.NewGuid().ToString(),
            StepSequence = 1,
            OperationId = "internal-fixture",
            CorrelationId = "internal-fixture",
            IdempotencyKey = "internal-fixture",
            Input = "synthetic input",
            DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"),
        }, Headers()).ResponseAsync);
        Assert.Equal(StatusCode.FailedPrecondition, rejected.StatusCode);
        Assert.Equal(0, sessions.Connections);
        Assert.Equal(0, sessions.Starts);
    }

    private static ServiceProvider Worker(LostReply runtime) => new ServiceCollection().AddLogging()
        .AddSingleton(TimeProvider.System)
        .AddSingleton<IOptions<WorkerExecutionOptions>>(Options.Create(new WorkerExecutionOptions { Address = "http://internal-fixture", ApiKey = WorkerKey, DeadlineSeconds = 20 }))
        .AddSingleton<IOptions<IntegrationsExecutionOptions>>(Options.Create(new IntegrationsExecutionOptions { Address = "http://internal-fixture", ApiKey = WorkerKey, DeadlineSeconds = 60 }))
        .AddSingleton(new RunProgress.RunProgressClient(runtime))
        .AddSingleton(new AiProviderExecution.AiProviderExecutionClient(runtime))
        .AddSingleton(new AgentRuntimeExecution.AgentRuntimeExecutionClient(runtime))
        .AddMassTransitTestHarness(c => c.AddConsumer<AiAgentRunConsumer>()).BuildServiceProvider(true);

    private async Task<ExecuteAiAgentRunV1> SeedRun()
    {
        var snapshot = new AgentSnapshot("Internal recovery", "internal-recovery", null, 1, "Ai", Guid.NewGuid(),
            "Fixture", "fixture", 1, null, "[]", "[]", 100, 100, 0, 1, "OpenClaw", connection.Id);
        var run = AgentRun.Create(Guid.NewGuid(), Guid.NewGuid(), connection.OwnerUserId, "internal-recovery",
            snapshot, "synthetic input", TestRunOutcome.Succeed, DateTimeOffset.UtcNow);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.Add(run); await db.SaveChangesAsync();
        return new(Guid.NewGuid(), run.Id, run.AgentId, run.OwnerUserId, run.AgentName, run.Input, string.Empty,
            "[]", "[]", 100, 100, 0, 1, 0, 0, string.Empty, run.CorrelationId, "OpenClaw", connection.Id);
    }

    private async Task<(AgentRun Run, ExternalExecution External)> History(Guid runId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        return (await db.AgentRuns.Include(r => r.Steps).AsNoTracking().SingleAsync(r => r.Id == runId),
            await db.ExternalExecutions.AsNoTracking().SingleAsync(x => x.AgentRunId == runId));
    }
    private AgentRuntimeStartRequest StartRequest() => new(connection.OwnerUserId, Guid.NewGuid(), 1, "internal-operation",
        "internal-correlation", Guid.NewGuid().ToString("N"), "synthetic private prompt", null,
        DateTimeOffset.UtcNow.AddMinutes(2), null, null, Guid.NewGuid());
    private ReadPersistedAgentRuntimeExecutionRequest ReadRequest(Guid execution) => new()
    {
        OwnerUserId = connection.OwnerUserId.ToString(),
        RuntimeConnectionId = connection.Id.ToString(),
        RuntimeType = "OpenClaw",
        ExecutionId = execution.ToString(),
    };

    private sealed class ProgressEvents : IRunTransport
    {
        public int TerminalApplications;
        public Task QueueAsync(AgentRun run, Guid messageId, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishStatusAsync(AgentRun run, RunStep? step, DateTimeOffset at, CancellationToken ct)
        {
            if (step is null && run.Status is AgentRunStatus.Succeeded or AgentRunStatus.Failed)
                Interlocked.Increment(ref TerminalApplications);
            return Task.CompletedTask;
        }
    }

    private sealed class Sessions : IOpenClawSessionFactory
    {
        public int Starts, Waits, Connections;
        public string UpstreamId { get; } = "synthetic-upstream-" + Guid.NewGuid().ToString("N");
        public Func<Task>? BeforeWait;
        public Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection c, OpenClawPairedMaterial m, CancellationToken ct)
        { Interlocked.Increment(ref Connections); return Task.FromResult<IOpenClawSession>(new Session(this)); }
        private sealed class Session(Sessions owner) : IOpenClawSession
        {
            public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest r, CancellationToken ct,
                OpenClawSystemInstructions? instructions = null)
            { Interlocked.Increment(ref owner.Starts); return Task.FromResult(new OpenClawAccepted(owner.UpstreamId)); }
            public async Task<OpenClawObservation> WaitAsync(string runId, string? turnId, CancellationToken ct)
            {
                Assert.Equal(owner.UpstreamId, runId);
                Interlocked.Increment(ref owner.Waits);
                if (owner.BeforeWait is not null) await owner.BeforeWait();
                return new(new(AgentRuntimeExecutionState.Succeeded, Output, null, null, null), "synthetic-turn-not-run-id");
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class LostReply(CallInvoker inner, IServiceProvider services, AgentRuntimeConnection connection, string mode) : CallInvoker
    {
        public int Starts, Reads, Observations;
        private int begins;
        public TaskCompletionSource<OpenClawExecutionBinding> Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DropReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ThirdBegin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TerminalReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options, TRequest request)
        {
            if (request is StartAgentRuntimeRequest start)
                return new(TraceFailure(StartLost<TResponse>(start, options), method.Name), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
            if (request is ReadPersistedAgentRuntimeExecutionRequest) Interlocked.Increment(ref Reads);
            if (request is GetAgentRuntimeStatusRequest) Interlocked.Increment(ref Observations);
            var actual = inner.AsyncUnaryCall(method, host, options, request);
            var response = TraceFailure(actual.ResponseAsync, method.Name);
            if (request is BeginRunRequest) response = TrackBegin(response);
            if (request is CompleteRunRequest) response = TrackCompletion(response);
            return new(response, actual.ResponseHeadersAsync, actual.GetStatus, actual.GetTrailers, actual.Dispose);
        }
        private async Task<T> TrackCompletion<T>(Task<T> task)
        {
            var response = await task; // Commit precedes the successful HTTP/2 reply.
            TerminalReply.TrySetResult();
            return response;
        }
        private async Task<T> TraceFailure<T>(Task<T> response, string operation)
        {
            try { return await response; }
            catch (Exception error)
            {
                Committed.TrySetException(new InvalidOperationException("Internal fixture failed before Accepted barrier: " + operation
                    + " / " + error.GetType().Name + (error is RpcException rpc ? " / " + rpc.StatusCode + " / " + rpc.Status.Detail : string.Empty)));
                throw;
            }
        }
        private async Task<T> TrackBegin<T>(Task<T> task)
        {
            var response = await task;
            if (Interlocked.Increment(ref begins) == 3) ThirdBegin.TrySetResult();
            return response;
        }
        private async Task<T> StartLost<T>(StartAgentRuntimeRequest r, CallOptions options)
        {
            Assert.Equal(WorkerKey, options.Headers!.Single(x => x.Key == "x-worker-api-key").Value);
            Assert.Equal(1, Interlocked.Increment(ref Starts));
            await using var scope = services.CreateAsyncScope();
            OpenClawExecutionBinding binding;
            if (mode == "accepted")
            {
                var result = await scope.ServiceProvider.GetRequiredService<OpenClawInternalRuntime>().StartAsync(connection.Id,
                    new(Guid.Parse(r.OwnerUserId), Guid.Parse(r.RunId), r.StepSequence, r.OperationId, r.CorrelationId,
                        r.IdempotencyKey, r.Input, string.IsNullOrWhiteSpace(r.SystemPrompt) ? null : r.SystemPrompt,
                        DateTimeOffset.Parse(r.DeadlineAt, CultureInfo.InvariantCulture), null, null, Guid.Parse(r.ExecutionId)), default);
                Assert.Equal(AgentRuntimeExecutionState.Submitted, result.State);
                // Confirm the durable commit through an independent context, not the returned object.
                await using var confirmation = services.CreateAsyncScope();
                binding = await confirmation.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                    .Set<OpenClawExecutionBinding>().AsNoTracking().SingleAsync(x => x.ExecutionId == Guid.Parse(r.ExecutionId));
                Assert.Equal("Accepted", binding.Status);
            }
            else
            {
                binding = new OpenClawExecutionBinding
                {
                    OwnerUserId = connection.OwnerUserId,
                    RuntimeConnectionId = connection.Id,
                    ExecutionId = Guid.Parse(r.ExecutionId),
                    IdempotencyKey = r.IdempotencyKey,
                    RequestHash = new string('A', 64),
                    CredentialVersion = 1,
                    EndpointHash = OpenClawEndpoint.ConfigurationHash(connection),
                    ClaimToken = Guid.NewGuid(),
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                if (mode == "unknown")
                    Assert.True(await scope.ServiceProvider.GetRequiredService<IOpenClawExecutionStore>().ClaimAsync(binding, default));
            }
            Committed.TrySetResult(binding);
            await DropReply.Task.WaitAsync(TimeSpan.FromSeconds(30));
            throw new RpcException(new Status(StatusCode.Unavailable, "Synthetic lost acceptance response."));
        }
        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o, TRequest r) => throw new NotSupportedException();
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o, TRequest r) => throw new NotSupportedException();
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o) => throw new NotSupportedException();
        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o) => throw new NotSupportedException();
    }
}
