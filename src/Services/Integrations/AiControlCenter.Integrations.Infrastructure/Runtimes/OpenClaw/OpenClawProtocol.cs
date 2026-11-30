using System.Text.Json;
using AiControlCenter.Integrations.Application;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal static class OpenClawProtocol
{
    public static string? Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    public static OpenClawObservation Observe(JsonElement payload, string runId, string? expectedTurnId, DateTimeOffset nextPoll)
    {
        OpenClawObservation Error(string code, bool ambiguous = true) => new(new(
            ambiguous ? AgentRuntimeExecutionState.Ambiguous : AgentRuntimeExecutionState.Failed,
            null, code, "OpenClaw result could not be safely confirmed.", null), null);
        if (Text(payload, "runId") != runId) return Error("openclaw_run_id_mismatch");
        var status = Text(payload, "status");
        var hasReceipt = payload.TryGetProperty("terminalReceipt", out var receipt) && receipt.ValueKind == JsonValueKind.Object;
        if ((status is "pending" or "timeout") && !hasReceipt)
            return new(new(AgentRuntimeExecutionState.Submitted, null, null, null, nextPoll), null);
        if (!hasReceipt || Text(receipt, "runId") != runId) return Error("openclaw_receipt_mismatch");
        var turnId = Text(receipt, "turnId");
        if (string.IsNullOrWhiteSpace(turnId) || turnId.Length > 256 || (expectedTurnId is not null && turnId != expectedTurnId))
            return Error("openclaw_turn_id_mismatch");
        if (status is "error" or "timeout") return Error("openclaw_terminal_error", false) with { TurnId = turnId };
        if (status != "ok") return Error("openclaw_terminal_state_invalid");
        if (!payload.TryGetProperty("terminalReply", out var reply) || Text(reply, "disposition") != "visible"
            || string.IsNullOrWhiteSpace(Text(reply, "text"))) return Error("openclaw_result_unavailable", false) with { TurnId = turnId };
        var text = Text(reply, "text")!;
        if (text.Length > 4000) return Error("openclaw_result_too_large", false) with { TurnId = turnId };
        return new(new(AgentRuntimeExecutionState.Succeeded, text, null, null, null), turnId);
    }
}
