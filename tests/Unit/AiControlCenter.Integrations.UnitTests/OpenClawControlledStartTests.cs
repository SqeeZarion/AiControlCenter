using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using Microsoft.Extensions.Options;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class OpenClawControlledStartTests
{
    [Fact]
    public async Task AdminGrantAloneIsNotEvidenceThatGatewayIsAvailable()
    {
        var fixture = new Fixture();
        var health = await fixture.Adapter.GetHealthAsync(fixture.Connection, null, default);
        Assert.False(health.Healthy);
        Assert.Equal(0, fixture.Connections);
        Assert.Equal(0, fixture.Starts);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("implicit")]
    [InlineData("replace")]
    [InlineData("unknown")]
    [InlineData("model")]
    [InlineData("tools")]
    public async Task UnsupportedRequestsNeverReachAdmissionOrWss(string scenario)
    {
        var fixture = new Fixture(scenario != "off");
        var request = fixture.Request with
        {
            SystemInstructionMode = scenario switch { "replace" => "ReplaceSystemPrompt", "unknown" => "arbitrary", _ => null },
            SystemPrompt = scenario is "implicit" or "replace" or "unknown" ? "synthetic instructions" : null,
            ModelRoutesJson = scenario == "model" ? "[{\"modelId\":\"unsupported\"}]" : "[]",
            ToolPolicyJson = scenario == "tools" ? "[\"unsupported\"]" : "[]",
        };
        var result = await fixture.Adapter.StartAsync(fixture.Connection, null, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, fixture.ClaimCalls);
        Assert.Equal(0, fixture.Connections);
        Assert.Null(fixture.Binding);
    }

    [Fact]
    public async Task RevokeBeforeAtomicClaimPreventsWssAndBinding()
    {
        var fixture = new Fixture { DenyAdmission = true };
        var result = await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("openclaw_approval_required", result.SafeErrorCode);
        Assert.Equal(0, fixture.Connections);
        Assert.Null(fixture.Binding);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FeatureAndGrantAreBothRequiredAndNeverImplyGlobalVerification(bool enabled, bool approved)
    {
        var fixture = new Fixture(enabled) { DenyAdmission = !approved };
        var capabilities = await fixture.Adapter.GetCapabilitiesAsync(fixture.Connection, null, default);
        Assert.Equal(enabled && approved, capabilities.SupportsStart);
        Assert.Equal(enabled && approved, capabilities.ControlledExecutionEnabled);
        Assert.False(capabilities.VerifiedContract);
        Assert.Equal(enabled, capabilities.Experimental); // Default-off keeps the pre-existing unsupported capabilities.
        Assert.Equal(0, fixture.Connections);
        Assert.Null(fixture.Binding);
    }

    [Fact]
    public async Task DeadlineExpiringDuringWssPreparationNeverSendsAgent()
    {
        var fixture = new Fixture { ExpireOnConnect = true };
        var result = await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State); // Committed claim, conservatively not reusable.
        Assert.Equal(0, fixture.Starts);
        Assert.NotNull(fixture.Binding);
    }

    [Fact]
    public async Task UnsavedConnectionCapabilitiesDenyWithoutPreventingConnectionCreation()
    {
        var fixture = new Fixture { MissingConnection = true };
        var capabilities = await fixture.Adapter.GetCapabilitiesAsync(fixture.Connection, null, default);
        Assert.False(capabilities.SupportsStart);
        Assert.Equal("openclaw_approval_required", capabilities.SafeReason);
        Assert.Equal(0, fixture.Connections);
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("claim")]
    public async Task UnknownStorageOutcomeCannotBecomePermissionToDispatch(string stage)
    {
        var fixture = new Fixture { StoreFailure = stage };
        var result = await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Equal(0, fixture.Connections);
        Assert.Equal(0, fixture.Starts);
        Assert.Null(fixture.Binding);
    }

    [Fact]
    public async Task ProfileAgentAndExplicitInstructionsReachSeparateFieldsAndAcceptanceIsPersisted()
    {
        var fixture = new Fixture();
        var request = fixture.Request with { SystemInstructionMode = "AdditionalSystemInstructions", SystemPrompt = "synthetic additive marker" };
        var result = await fixture.Adapter.StartAsync(fixture.Connection, null, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Submitted, result.State);
        Assert.Equal("saved-upstream", fixture.Binding!.UpstreamRunId);
        Assert.Equal("Accepted", fixture.Binding.Status);
        Assert.Equal("prepared-agent", fixture.Parameters!["agentId"]);
        Assert.StartsWith("agent:prepared-agent:", (string)fixture.Parameters["sessionKey"]);
        Assert.Equal(request.Input, fixture.Parameters["message"]);
        Assert.Equal(request.SystemPrompt, fixture.Parameters["extraSystemPrompt"]);
        Assert.DoesNotContain(request.SystemPrompt!, JsonSerializer.Serialize(fixture.Binding));
    }

    [Fact]
    public async Task LostCallerReplyAfterAcceptanceRecoversSameIdWithoutAnotherAgent()
    {
        var fixture = new Fixture();
        _ = await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default); // Discard caller reply AFTER persist.
        fixture.DenyAdmission = true; // A later revoke cannot force another admission or Start.
        var recovered = await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default);
        Assert.Equal("saved-upstream", recovered.ExternalExecutionId);
        Assert.Equal(1, fixture.Starts);
        Assert.Equal(1, fixture.Connections);
        Assert.Equal(1, fixture.ClaimCalls);
    }

    [Fact]
    public async Task LostAcceptancePersistenceRemainsUnknownAndCannotRedispatch()
    {
        var fixture = new Fixture { LoseAcceptCommit = true };
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, (await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default)).State);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, (await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default)).State);
        Assert.Equal(1, fixture.Starts);
        Assert.Equal(1, fixture.Connections);
        Assert.Null(fixture.Binding!.UpstreamRunId);
    }

    [Fact]
    public async Task ChangedProfileAgentCannotBeDispatchedUnderOldInstructions()
    {
        var fixture = new Fixture { LoadChangedAgent = true };
        var result = await fixture.Adapter.StartAsync(fixture.Connection, null, fixture.Request, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, fixture.Connections);
    }

    private sealed class Fixture : IOpenClawRuntimeCredentials, IOpenClawExecutionStore, IOpenClawControlledAdmission,
        IOpenClawSessionFactory, IOpenClawSession, IOpenClawExecutionControl
    {
        internal AgentRuntimeConnection Connection { get; }
        internal AgentRuntimeStartRequest Request { get; }
        internal ControlledOpenClawAgentRuntimeAdapter Adapter { get; }
        internal OpenClawExecutionBinding? Binding;
        internal string? StoreFailure;
        internal Dictionary<string, object>? Parameters;
        internal bool DenyAdmission, LoseAcceptCommit, LoadChangedAgent, ExpireOnConnect, MissingConnection;
        internal int ClaimCalls, Connections, Starts;
        private readonly Clock clock = new();
        internal Fixture(bool enabled = true)
        {
            Connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw, "synthetic",
                "https://gateway:18789", null, null, Profile("prepared-agent"), DateTimeOffset.UtcNow);
            Request = new(Connection.OwnerUserId, Guid.NewGuid(), 1, "op", "correlation", "key", "synthetic user marker", null,
                DateTimeOffset.UtcNow.AddMinutes(1), null, null, Guid.NewGuid(), ModelRoutesJson: "[]", ToolPolicyJson: "[]");
            var runtime = new OpenClawInternalRuntime(this, this, this, new(new HashSet<string> { "gateway" }), clock, this);
            Adapter = new(this, Options.Create(new OpenClawExecutionOptions { Enabled = enabled }), runtime);
        }
        private static string Profile(string agent) => new OpenClawProfileConfiguration(OpenClawProfileConfiguration.Contract, 4,
            agent, "AdditionalSystemInstructions", "SystemTrust", null).ToJson();
        public Task<(AgentRuntimeConnection Connection, int Version, OpenClawPairedMaterial Material)> LoadAsync(Guid owner, Guid connection,
            int? version, string? expectedEndpointHash, CancellationToken token)
        {
            if (LoadChangedAgent) Connection.Replace(Connection.DisplayName, Connection.Endpoint, Profile("changed-agent"), null, null, DateTimeOffset.UtcNow);
            return Task.FromResult((Connection, 1, new OpenClawPairedMaterial
            { PrivateSeedBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), DeviceToken = "synthetic", DeviceTokenOnly = true }));
        }
        public Task<OpenClawExecutionBinding?> FindAsync(Guid owner, Guid connection, Guid execution, string key, CancellationToken ct) => StoreFailure == "lookup"
            ? throw new OpenClawTransportException("openclaw_store_unavailable") : Task.FromResult(Binding);
        public Task<bool> ClaimAsync(OpenClawExecutionBinding binding, CancellationToken ct)
        {
            ClaimCalls++;
            if (StoreFailure == "claim") throw new OpenClawTransportException("openclaw_store_unavailable");
            if (DenyAdmission) throw new OpenClawTransportException("openclaw_approval_required");
            Assert.Equal(0, Connections); // Admission is committed before ANY WSS.
            Binding = binding;
            return Task.FromResult(true);
        }
        public Task AcceptAsync(OpenClawExecutionBinding binding, string runId, CancellationToken ct)
        {
            if (LoseAcceptCommit) throw new OpenClawTransportException("openclaw_store_unavailable");
            binding.UpstreamRunId = runId; binding.Status = "Accepted";
            return Task.CompletedTask;
        }
        public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding binding, OpenClawObservation observation, CancellationToken ct) => throw new NotSupportedException();
        public Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection c, OpenClawPairedMaterial material, CancellationToken ct)
        { Connections++; Assert.NotNull(Binding); if (ExpireOnConnect) clock.Now = Request.DeadlineAt.AddSeconds(1); return Task.FromResult<IOpenClawSession>(this); }
        public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken ct, OpenClawSystemInstructions? instructions = null)
        { Starts++; Parameters = instructions!.AgentParameters(request); return Task.FromResult(new OpenClawAccepted("saved-upstream")); }
        public Task<OpenClawObservation> WaitAsync(string runId, string? turnId, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<OpenClawExecutionAccess> GetAsync(Guid owner, Guid connection, CancellationToken ct) => MissingConnection
            ? throw new KeyNotFoundException() : Task.FromResult(new OpenClawExecutionAccess(!DenyAdmission, "synthetic"));
        public Task<OpenClawExecutionAccess> SetAsync(Guid owner, Guid connection, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
