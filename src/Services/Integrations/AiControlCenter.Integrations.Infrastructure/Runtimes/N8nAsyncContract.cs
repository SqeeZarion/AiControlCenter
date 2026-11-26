using System.Text.Json;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

internal static class N8nAsyncContract
{
    public const string Version = "aicontrolcenter.n8n-async.v2";
    public const string WorkflowId = "AiCCN8nAsyncV2";
    public const string WebhookPath = "webhook/aicontrolcenter-agent-async-v2";
    public static bool IsAsync(AgentRuntimeConnection connection)
    {
        using var json = JsonDocument.Parse(connection.ConfigurationJson);
        return json.RootElement.TryGetProperty("contract", out var version) && version.GetString() == Version;
    }
}
