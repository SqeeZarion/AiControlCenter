using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class OpenClawSystemInstructionsTests
{
    private static readonly string[] AdditionalParameterNames = ["deliver", "extraSystemPrompt", "idempotencyKey", "message", "sessionKey"];
    [Fact]
    public void ExplicitAdditionalModeKeepsSystemAndUserFieldsSeparateWithoutOverrides()
    {
        var request = Request();
        var instructions = new OpenClawSystemInstructions(OpenClawSystemInstructionMode.AdditionalSystemInstructions, "synthetic additional rule");
        var parameters = JsonSerializer.SerializeToElement(instructions.AgentParameters(request));
        Assert.True(parameters.GetProperty("message").GetString() == request.Input);
        Assert.True(parameters.GetProperty("extraSystemPrompt").GetString() == instructions.Text);
        Assert.Equal(AdditionalParameterNames,
            parameters.EnumerateObject().Select(x => x.Name).Order().ToArray());
        Assert.False(instructions.ToString().Contains(instructions.Text!, StringComparison.Ordinal));
        var hash = instructions.BindHash("synthetic-original-hash");
        Assert.Equal(64, hash.Length);
        Assert.NotEqual(hash, (instructions with { Text = "different rule" }).BindHash("synthetic-original-hash"));
        Assert.NotEqual(hash, OpenClawSystemInstructions.None.BindHash("synthetic-original-hash"));
    }

    [Fact]
    public void NoInstructionsPreservesLegacyParametersAndBindingHash()
    {
        var parameters = OpenClawSystemInstructions.None.AgentParameters(Request());
        Assert.False(parameters.ContainsKey("extraSystemPrompt"));
        Assert.Equal(4, parameters.Count);
        Assert.Equal("legacy-binding-hash", OpenClawSystemInstructions.None.BindHash("legacy-binding-hash"));
    }

    [Fact]
    public async Task LegacySystemPromptIsNotImplicitConsentToAdditionalSemantics()
    {
        var store = new NoStore();
        var sockets = new NoSocket();
        var runtime = new OpenClawInternalRuntime(null!, store, sockets, new(new HashSet<string> { "gateway" }));
        var result = await runtime.StartAsync(Guid.NewGuid(), Request() with { SystemPrompt = "synthetic legacy rules" }, default);
        Assert.Equal("openclaw_system_prompt_semantics_required", result.SafeErrorCode);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, store.Lookups);
        Assert.Equal(0, sockets.Connections);
    }

    [Theory]
    [InlineData(2, 1, false, "openclaw_instruction_mode_unsupported")]
    [InlineData(99, 1, false, "openclaw_instruction_mode_unsupported")]
    [InlineData(0, 1, false, "openclaw_additional_instructions_invalid")]
    [InlineData(1, 0, false, "openclaw_additional_instructions_invalid")]
    [InlineData(1, 2, false, "openclaw_additional_instructions_invalid")]
    [InlineData(0, 0, true, "openclaw_system_prompt_semantics_required")]
    [InlineData(1, 1, true, "openclaw_system_prompt_semantics_required")]
    public async Task UnsupportedSemanticsFailBeforeBindingLookupOrNetwork(int mode, int textCase, bool legacyPrompt, string code)
    {
        var store = new NoStore();
        var sockets = new NoSocket();
        var runtime = new OpenClawInternalRuntime(null!, store, sockets, new(new HashSet<string> { "gateway" }));
        var request = Request() with { SystemPrompt = legacyPrompt ? "synthetic legacy system prompt" : null };
        // Test display names/reports contain case IDs, never instruction text.
        var instructions = new OpenClawSystemInstructions((OpenClawSystemInstructionMode)mode,
            textCase switch { 0 => null, 1 => "synthetic instruction", _ => "   " });
        var result = await runtime.StartAsync(Guid.NewGuid(), request, instructions, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(code, result.SafeErrorCode);
        Assert.Equal(0, store.Lookups);
        Assert.Equal(0, sockets.Connections);
        Assert.Null(result.ExternalExecutionId);
        var error = Assert.Throws<OpenClawTransportException>(() => instructions.AgentParameters(request));
        Assert.Equal(code, error.Code);
        Assert.Equal("OpenClaw operation failed; inspect the safe code.", error.Message);
    }

    [Theory]
    [InlineData(16000, true)]
    [InlineData(16001, false)]
    public void AdditionalInstructionSizeIsBounded(int length, bool supported)
    {
        var instructions = new OpenClawSystemInstructions(OpenClawSystemInstructionMode.AdditionalSystemInstructions, new string('x', length));
        if (supported) instructions.Validate(Request());
        else Assert.Equal("openclaw_additional_instructions_invalid",
            Assert.Throws<OpenClawTransportException>(() => instructions.Validate(Request())).Code);
    }

    private static AgentRuntimeStartRequest Request() => new(Guid.NewGuid(), Guid.NewGuid(), 1, "synthetic-operation",
        "synthetic-correlation", "synthetic-key", "synthetic user input", null, DateTimeOffset.UtcNow.AddMinutes(1), null, null, Guid.NewGuid());

    private sealed class NoSocket : IOpenClawSessionFactory
    {
        internal int Connections;
        public Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken ct)
        { Connections++; throw new InvalidOperationException("Unexpected network access."); }
    }

    private sealed class NoStore : IOpenClawExecutionStore
    {
        internal int Lookups;
        public Task<OpenClawExecutionBinding?> FindAsync(Guid o, Guid c, Guid e, string k, CancellationToken ct)
        { Lookups++; throw new InvalidOperationException("Unexpected binding lookup."); }
        public Task<bool> ClaimAsync(OpenClawExecutionBinding b, CancellationToken ct) => throw new InvalidOperationException("Unexpected claim.");
        public Task AcceptAsync(OpenClawExecutionBinding b, string runId, CancellationToken ct) => throw new InvalidOperationException("Unexpected acceptance.");
        public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding b, OpenClawObservation observation, CancellationToken ct) => throw new InvalidOperationException("Unexpected completion.");
    }
}
