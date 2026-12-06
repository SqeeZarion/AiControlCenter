using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Application;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal enum OpenClawSystemInstructionMode { None, AdditionalSystemInstructions, ReplaceSystemPrompt }

// Explicit internal consent to additive semantics. Never inferred from the delegated SystemPrompt field.
internal sealed record OpenClawSystemInstructions(OpenClawSystemInstructionMode Mode, string? Text = null, string? ProfileAgentId = null)
{
    internal static OpenClawSystemInstructions None { get; } = new(OpenClawSystemInstructionMode.None);

    internal void Validate(AgentRuntimeStartRequest request)
    {
        if (request.SystemPrompt is not null)
            throw new OpenClawTransportException("openclaw_system_prompt_semantics_required");
        if (Mode is not (OpenClawSystemInstructionMode.None or OpenClawSystemInstructionMode.AdditionalSystemInstructions))
            throw new OpenClawTransportException("openclaw_instruction_mode_unsupported");
        if (Mode == OpenClawSystemInstructionMode.None ? Text is not null : string.IsNullOrWhiteSpace(Text) || Text.Length > 16000)
            throw new OpenClawTransportException("openclaw_additional_instructions_invalid");
    }

    internal Dictionary<string, object> AgentParameters(AgentRuntimeStartRequest request)
    {
        Validate(request);
        var parameters = new Dictionary<string, object>
        {
            ["message"] = request.Input,
            ["sessionKey"] = "agent:" + (ProfileAgentId ?? "main") + ":aicc-" + request.ExecutionId!.Value.ToString("N"),
            ["idempotencyKey"] = request.IdempotencyKey,
            ["deliver"] = false,
        };
        if (ProfileAgentId is not null) parameters["agentId"] = ProfileAgentId;
        // Pinned 2026.11.3 AgentParamsSchema + system-prompt renderer: additive, not replacement.
        if (Mode == OpenClawSystemInstructionMode.AdditionalSystemInstructions) parameters["extraSystemPrompt"] = Text!;
        return parameters;
    }

    internal string BindHash(string originalRequestHash)
    {
        if (Mode == OpenClawSystemInstructionMode.None && ProfileAgentId is null) return originalRequestHash;
        var values = new Dictionary<string, object?>
        {
            ["originalRequestHash"] = originalRequestHash,
            ["instructionMode"] = Mode.ToString(),
            ["additionalSystemInstructions"] = Text,
        };
        if (ProfileAgentId is not null) values["profileAgentId"] = ProfileAgentId;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    }

    public override string ToString() => "[OpenClaw system instructions: text suppressed]";
}
