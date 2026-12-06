using System.Net;
using System.Text.Json;
using AiControlCenter.Contracts.V1;
using AiControlCenter.Grpc.Contracts.V1;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace AiControlCenter.Services.IntegrationTests;

// Real PostgreSQL and authenticated HTTP/2 reporting, real Worker consumer.
// Only the external runtime rejection is synthetic; no WSS/model or application-image E2E claim.
public sealed class ExternalExecutionPreflightReportingTests : IAsyncLifetime
{
    private const string Key = "synthetic-preflight-reporting-worker-key";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly Events events = new();
    private WebApplication app = null!;
    private GrpcChannel channel = null!;
    private RunProgress.RunProgressClient Client => new(channel);
    private static Metadata Headers() => new() { { "x-worker-api-key", Key } };

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        { [WebHostDefaults.ServerUrlsKey] = "", ["ConnectionStrings:OrchestratorDatabase"] = postgres.GetConnectionString() });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddOrchestratorInfrastructure(builder.Configuration);
        builder.Services.AddSingleton<IOptions<WorkerGrpcOptions>>(Options.Create(new WorkerGrpcOptions { ApiKey = Key }));
        builder.Services.AddSingleton<IRunTransport>(events);
        builder.Services.AddScoped<AgentRunApplicationService>(p => new(
            p.GetRequiredService<IAgentRunRepository>(), p.GetRequiredService<IOrchestratorUnitOfWork>(),
            null!, null!, p.GetRequiredService<IRunTransport>(), TimeProvider.System, null!, null!));
        builder.Services.AddScoped<ExternalExecutionApplicationService>(p => new(
            p.GetRequiredService<IAgentRunRepository>(), p.GetRequiredService<IExternalExecutionRepository>(),
            p.GetRequiredService<IOrchestratorUnitOfWork>(), TimeProvider.System, null!));
        app = builder.Build();
        app.MapGrpcService<RunProgressGrpcService>();
        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.MigrateAsync();
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { UseProxy = false } });
    }

    public async Task DisposeAsync()
    {
        channel?.Dispose();
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
        await postgres.DisposeAsync();
    }

    [Theory]
    [InlineData("OpenClaw")]
    [InlineData("Hermes")]
    [InlineData("N8n")]
    public async Task WorkerPreflightRejectionPersistsFailedNotStartedWithoutUpstream(string runtime)
    {
        var seed = await Seed(runtime, false);
        var rejected = new RejectedRuntime();
        await using var provider = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
            .AddSingleton<IOptions<WorkerExecutionOptions>>(Options.Create(new WorkerExecutionOptions { Address = "http://orchestrator.test", ApiKey = Key, DeadlineSeconds = 10 }))
            .AddSingleton<IOptions<IntegrationsExecutionOptions>>(Options.Create(new IntegrationsExecutionOptions { Address = "http://runtime.test", ApiKey = Key, DeadlineSeconds = 10 }))
            .AddSingleton(Client)
            .AddSingleton(new AgentRuntimeExecution.AgentRuntimeExecutionClient(rejected))
            .AddSingleton(new AiProviderExecution.AiProviderExecutionClient(rejected))
            .AddMassTransitTestHarness(c => c.AddConsumer<AiAgentRunConsumer>()).BuildServiceProvider(true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(seed.Job);
            await events.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(await harness.GetConsumerHarness<AiAgentRunConsumer>().Consumed.Any<ExecuteAiAgentRunV1>());
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var execution = await db.ExternalExecutions.AsNoTracking().SingleAsync();
            var run = await db.AgentRuns.AsNoTracking().Include(x => x.Steps).SingleAsync();
            Assert.Equal(seed.Job.RunId, execution.AgentRunId);
            Assert.Equal(ExternalExecutionStatus.Failed, execution.Status);
            Assert.Equal("runtime_preflight_failed", execution.SafeErrorCode);
            Assert.Null(execution.ExternalExecutionId);
            Assert.Equal(ExternalDispatchState.NotStarted, execution.DispatchState);
            Assert.NotNull(execution.CompletedAt);
            Assert.Equal(AgentRunStatus.Failed, run.Status);
            Assert.Equal(RunStepStatus.Failed, Assert.Single(run.Steps).Status);
            Assert.NotNull(run.Steps.Single().CompletedAt);
            Assert.Equal(1, rejected.Starts);
        }
        finally { await harness.Stop(); }
    }

    [Theory]
    [InlineData("OpenClaw", "runtime_preflight_failed")]
    [InlineData("Hermes", "another_safe_rejection")]
    [InlineData("N8n", "another_safe_rejection")]
    public async Task ExplicitNotStartedIsEvidenceNotAnErrorString(string runtime, string code)
    {
        var seed = await Seed(runtime, true);
        var request = Report(seed, "Failed", "NotStarted");
        request.SafeErrorCode = code;
        request.Result = "not a generation result";
        Assert.False((await Client.ReportExternalExecutionAsync(request, Headers())).AlreadyApplied);
        var saved = await Saved(seed);
        Assert.Equal(ExternalExecutionStatus.Failed, saved.Status);
        Assert.Equal(ExternalDispatchState.NotStarted, saved.DispatchState);
        Assert.Equal(code, saved.SafeErrorCode);
        Assert.Null(saved.ExternalExecutionId);
        Assert.Null(saved.Result);
        Assert.NotNull(saved.CompletedAt);
        var snapshot = JsonSerializer.Serialize(saved);
        Assert.True((await Client.ReportExternalExecutionAsync(request, Headers())).AlreadyApplied);
        Assert.Equal(snapshot, JsonSerializer.Serialize(await Saved(seed)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("999")]
    [InlineData("NotStarted ")]
    public async Task MissingOrDefaultWireEvidenceCannotConfirmNoSend(string? field)
    {
        var seed = await Seed("OpenClaw", true);
        var before = JsonSerializer.Serialize(await Saved(seed));
        var error = await Assert.ThrowsAsync<RpcException>(() => Client.ReportExternalExecutionAsync(
            Report(seed, "Failed", field), Headers()).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Equal(before, JsonSerializer.Serialize(await Saved(seed)));
    }

    [Fact]
    public async Task DefaultApplicationEnumAndMatchingErrorCodeAreNotConfirmation()
    {
        var seed = await Seed("OpenClaw", true);
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ExternalExecutionApplicationService>().ReportAsync(new(
            seed.ExecutionId!.Value, seed.Job.RunId, seed.Job.MessageId, ExternalExecutionStatus.Failed,
            default, null, null, "runtime_preflight_failed", "synthetic failure without evidence", null), default);
        var saved = await Saved(seed);
        Assert.Equal(ExternalExecutionStatus.Failed, saved.Status);
        Assert.Equal(ExternalDispatchState.DispatchStarted, saved.DispatchState);
        Assert.Equal("runtime_preflight_failed", saved.SafeErrorCode);
    }

    [Theory]
    [InlineData("Submitted")]
    [InlineData("Running")]
    public async Task LatePreflightReportCannotUndoAcceptedExecution(string state)
    {
        var seed = await Seed("OpenClaw", true);
        var accepted = Report(seed, state, "TransportAccepted");
        accepted.ExternalExecutionId = "confirmed-upstream";
        await Client.ReportExternalExecutionAsync(accepted, Headers());
        var before = JsonSerializer.Serialize(await Saved(seed));
        Assert.True((await Client.ReportExternalExecutionAsync(Report(seed, "Failed", "NotStarted"), Headers())).AlreadyApplied);
        Assert.Equal(before, JsonSerializer.Serialize(await Saved(seed)));
    }

    [Theory]
    [InlineData("Succeeded")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    [InlineData("TimedOut")]
    [InlineData("Ambiguous")]
    public async Task TerminalOutcomeIdTimestampsAndResultSurviveLateOrRepeatedReports(string state)
    {
        var seed = await Seed("Hermes", true);
        var accepted = Report(seed, "Submitted", "TransportAccepted");
        accepted.ExternalExecutionId = "confirmed-upstream";
        await Client.ReportExternalExecutionAsync(accepted, Headers());
        var terminal = Report(seed, state, state == "Ambiguous" ? "OutcomeUnknown" : "TransportAccepted");
        terminal.ExternalExecutionId = "confirmed-upstream";
        terminal.Result = state == "Succeeded" ? "persisted synthetic result" : "";
        await Client.ReportExternalExecutionAsync(terminal, Headers());
        var before = JsonSerializer.Serialize(await Saved(seed));
        foreach (var late in new[] { Report(seed, "Failed", "NotStarted"), accepted, terminal })
        {
            Assert.True((await Client.ReportExternalExecutionAsync(late, Headers())).AlreadyApplied);
            Assert.Equal(before, JsonSerializer.Serialize(await Saved(seed)));
        }
    }

    [Fact]
    public async Task UnknownSendBoundaryCannotBeReclassifiedAsNotStarted()
    {
        var seed = await Seed("N8n", true);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            // Exercise a persisted uncertain boundary even before a terminal reconciliation report.
            await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE orchestrator.external_executions SET dispatch_state='OutcomeUnknown' WHERE id={seed.ExecutionId!.Value}");
        }
        var before = JsonSerializer.Serialize(await Saved(seed));
        Assert.True((await Client.ReportExternalExecutionAsync(Report(seed, "Failed", "NotStarted"), Headers())).AlreadyApplied);
        Assert.Equal(before, JsonSerializer.Serialize(await Saved(seed)));
    }

    [Fact]
    public async Task ContradictoryUpstreamOrWrongMessageCannotConfirmPreflightRejection()
    {
        var seed = await Seed("OpenClaw", true);
        var before = JsonSerializer.Serialize(await Saved(seed));
        var contradictory = Report(seed, "Failed", "NotStarted");
        contradictory.ExternalExecutionId = "claimed-upstream";
        Assert.True((await Client.ReportExternalExecutionAsync(contradictory, Headers())).AlreadyApplied);
        var wrongMessage = Report(seed, "Failed", "NotStarted");
        wrongMessage.MessageId = Guid.NewGuid().ToString();
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() =>
            Client.ReportExternalExecutionAsync(wrongMessage, Headers()).ResponseAsync)).StatusCode);
        Assert.Equal(before, JsonSerializer.Serialize(await Saved(seed)));
    }

    private static ReportExternalExecutionRequest Report(Seeded seed, string state, string? evidence) => new()
    {
        RunId = seed.Job.RunId.ToString(),
        MessageId = seed.Job.MessageId.ToString(),
        ExecutionId = seed.ExecutionId!.Value.ToString(),
        Status = state,
        DispatchState = evidence ?? "",
        SafeErrorCode = "runtime_preflight_failed",
        SafeError = "synthetic preflight rejection",
    };

    private async Task<ExternalExecution> Saved(Seeded seed)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().ExternalExecutions.AsNoTracking()
            .SingleAsync(x => x.Id == seed.ExecutionId!.Value);
    }

    private async Task<Seeded> Seed(string runtime, bool started)
    {
        var now = DateTimeOffset.UtcNow.AddSeconds(-10);
        var message = Guid.NewGuid();
        var connection = Guid.NewGuid();
        var run = AgentRun.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "preflight-reporting",
            new("Agent", "agent", null, 1, "Ai", Guid.NewGuid(), "Direction", "direction", 1,
                "synthetic instructions", "[]", "[]", 100, 100, 1, 1, runtime, connection,
                runtime == "OpenClaw" ? "AdditionalSystemInstructions" : null), "synthetic user input", TestRunOutcome.Succeed, now);
        ExternalExecution? execution = null;
        if (started)
        {
            run.Begin(message, now.AddSeconds(1));
            run.ReportStep(message, 1, "AI execution", RunStepStatus.Running, null, now.AddSeconds(2));
            execution = ExternalExecution.Create(Guid.NewGuid(), run.Id, run.OwnerUserId, run.Steps.Single().Id, 1,
                runtime, connection, "operation", run.CorrelationId, "key", now.AddMinutes(5), now.AddSeconds(3));
            execution.MarkDispatchStarted(now.AddSeconds(4));
        }
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.Add(run); if (execution is not null) db.Add(execution);
        await db.SaveChangesAsync();
        return new(new(message, run.Id, run.AgentId, run.OwnerUserId, run.AgentName, run.Input, run.SystemPrompt!,
            "[]", "[]", 100, 100, 1, 1, 0, 0, "", run.CorrelationId, runtime, connection, run.SystemInstructionMode), execution?.Id);
    }

    private sealed record Seeded(ExecuteAiAgentRunV1 Job, Guid? ExecutionId);
    private sealed class Events : IRunTransport
    {
        public TaskCompletionSource Terminal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task QueueAsync(AgentRun run, Guid id, CancellationToken token) => throw new NotSupportedException();
        public Task PublishStatusAsync(AgentRun run, RunStep? step, DateTimeOffset at, CancellationToken token)
        { if (step is null && run.Status is AgentRunStatus.Failed or AgentRunStatus.Succeeded) Terminal.TrySetResult(); return Task.CompletedTask; }
    }

    private sealed class RejectedRuntime : CallInvoker
    {
        public int Starts;
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options, TRequest request)
        {
            Task<TResponse> response;
            if (request is StartAgentRuntimeRequest)
            { Interlocked.Increment(ref Starts); response = Task.FromException<TResponse>(new RpcException(new Status(StatusCode.FailedPrecondition, "synthetic pre-dispatch rejection"))); }
            else if (request is ValidateAgentRuntimeConnectionRequest)
                response = Task.FromResult((TResponse)(object)new ValidateAgentRuntimeConnectionReply { Available = true });
            else throw new NotSupportedException("No status/model call is permitted after rejection.");
            return new(response, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }
        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    }
}
