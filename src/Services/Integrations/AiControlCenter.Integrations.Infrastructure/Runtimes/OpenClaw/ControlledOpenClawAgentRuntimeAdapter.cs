using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using Microsoft.Extensions.Options;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

public sealed class OpenClawExecutionOptions
{
    public bool Enabled { get; set; }
}

internal interface IOpenClawControlledAdmission
{
    Task<bool> ClaimAsync(OpenClawExecutionBinding binding, CancellationToken token);
}

internal sealed class ControlledOpenClawAgentRuntimeAdapter(IOpenClawExecutionControl control,
    IOptions<OpenClawExecutionOptions> options, OpenClawInternalRuntime runtime) : IAgentRuntimeAdapter
{
    public AgentRuntimeKind RuntimeType => AgentRuntimeKind.OpenClaw;
    public async Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection, string? secret, CancellationToken cancellationToken)
    {
        var baseline = await new OpenClawAgentRuntimeAdapter().GetCapabilitiesAsync(connection, secret, cancellationToken);
        if (!options.Value.Enabled) return baseline with { SafeReason = "openclaw_execution_disabled" };
        OpenClawExecutionAccess access;
        try { access = await control.GetAsync(connection.OwnerUserId, connection.Id, cancellationToken); }
        catch (KeyNotFoundException) { access = new(false, "openclaw_approval_required"); } // New connection has not been saved yet.
        return baseline with
        {
            SupportsStart = access.Approved,
            SupportsStatus = true,
            SupportsPolling = true,
            Experimental = true,
            ControlledExecutionEnabled = access.Approved,
            SafeReason = access.Approved ? "openclaw_controlled_execution_approved" : access.Code
        };
    }
    public async Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret, CancellationToken cancellationToken)
    {
        var capabilities = await GetCapabilitiesAsync(connection, secret, cancellationToken);
        return new(capabilities.ControlledExecutionEnabled, capabilities.SafeReason,
            "Local administrative admission only; upstream agent/model/tools are not attested.", DateTimeOffset.UtcNow);
    }
    public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret, AgentRuntimeStartRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (!options.Value.Enabled) throw new OpenClawTransportException("openclaw_execution_disabled");
            if (!Empty(request.ModelRoutesJson) || !Empty(request.ToolPolicyJson)) throw new OpenClawTransportException("openclaw_overrides_unsupported");
            var profile = OpenClawProfileConfiguration.Parse(connection.ConfigurationJson);
            var mode = request.SystemInstructionMode switch
            {
                null or "None" when string.IsNullOrEmpty(request.SystemPrompt) => OpenClawSystemInstructionMode.None,
                "AdditionalSystemInstructions" when profile.InstructionMode == "AdditionalSystemInstructions" => OpenClawSystemInstructionMode.AdditionalSystemInstructions,
                _ => throw new OpenClawTransportException("openclaw_system_prompt_semantics_required"),
            };
            var instructions = new OpenClawSystemInstructions(mode, mode == OpenClawSystemInstructionMode.None ? null : request.SystemPrompt, profile.AgentId);
            // Only an explicit mode permits conversion of the separately persisted instruction field.
            return runtime.StartControlledAsync(connection.Id, request with { SystemPrompt = null }, instructions, cancellationToken);
        }
        catch (Exception error) when (error is OpenClawTransportException or OpenClawConnectionException or JsonException)
        {
            return Task.FromResult(new AgentRuntimeStartResult(AgentRuntimeExecutionState.Failed, AgentRuntimeDispatchEvidence.NotStarted,
                null, null, error is OpenClawTransportException typed ? typed.Code : "openclaw_profile_invalid", "OpenClaw preflight rejected this request.", null));
        }
    }
    public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret, string externalExecutionId, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentRuntimeStatusResult(AgentRuntimeExecutionState.Ambiguous, null, "openclaw_local_identity_required", "Observation requires the persisted local execution identity.", null));
    public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret, string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentRuntimeStatusResult(AgentRuntimeExecutionState.Failed, null, "openclaw_stop_unsupported", "Stop is not supported.", null));
    private static bool Empty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return true;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() == 0;
    }
}
