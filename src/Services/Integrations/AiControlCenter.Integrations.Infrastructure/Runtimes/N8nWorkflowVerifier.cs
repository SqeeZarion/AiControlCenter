using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using Microsoft.Extensions.Configuration;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes;

// The inspection credential is deployment-controlled, never accepted in connection JSON or returned in DTOs.
// Only GET is used: verification never executes a workflow or tests a model.
internal sealed class N8nWorkflowVerifier(IHttpClientFactory clients, IConfiguration configuration,
    AgentRuntimeEndpointPolicy endpointPolicy)
{
    public const string WorkflowId = "AiCCN8nWebhookV1";
    public const string Contract = "aicontrolcenter.n8n-webhook.v1";
    public const string WebhookPath = "webhook/aicontrolcenter-agent-v1";
    private const int MaximumBytes = 1_048_576;
    private static readonly byte[] Template = ReadTemplate();
    public static string ExpectedHash { get; } = ReadExpectedHash();
    private static string AsyncHash { get; } = ReadAsyncHash();
    public static string ExpectedHashFor(AgentRuntimeConnection connection) =>
        N8nAsyncContract.IsAsync(connection) ? AsyncHash : ExpectedHash;

    public bool IsConfigured(AgentRuntimeConnection connection) => Deployment(connection) is not null;

    public async Task<(string Hash, string Version)> VerifyAsync(AgentRuntimeConnection connection, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await InspectAsync(connection, deadline.Token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { throw Error("n8n_workflow_inspection_timeout"); }
        catch (Exception error) when (error is not N8nExecutionControlException
            && error is JsonException or InvalidOperationException or KeyNotFoundException or IOException
                or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
        { throw Error("n8n_workflow_inspection_failed"); }
    }

    private async Task<(string Hash, string Version)> InspectAsync(AgentRuntimeConnection connection, CancellationToken token)
    {
        endpointPolicy.Validate(connection.Endpoint);
        var deployment = Deployment(connection) ?? throw Error("n8n_verification_not_configured");
        using var config = JsonDocument.Parse(connection.ConfigurationJson);
        var asynchronous = N8nAsyncContract.IsAsync(connection);
        var expectedContract = asynchronous ? N8nAsyncContract.Version : Contract;
        var expectedPath = asynchronous ? N8nAsyncContract.WebhookPath : WebhookPath;
        var workflowId = asynchronous ? N8nAsyncContract.WorkflowId : WorkflowId;
        if (!config.RootElement.TryGetProperty("contract", out var contract) || contract.GetString() != expectedContract
            || !config.RootElement.TryGetProperty("webhookPath", out var path) || path.GetString() != expectedPath
            || connection.ProtectedSecret is null)
            throw Error("n8n_workflow_configuration_rejected");
        // Bounded, operator-provisioned, read-only workflow:read key. Never log/read arbitrary connection paths.
        var keyPath = deployment["ApiKeyPath"];
        if (string.IsNullOrWhiteSpace(keyPath)) throw Error("n8n_verification_not_configured");
        string key;
        await using (var file = new FileStream(keyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (file.Length is < 1 or > 8192) throw Error("n8n_verification_not_configured");
            using var reader = new StreamReader(file, Encoding.UTF8);
            key = (await reader.ReadToEndAsync(token)).Trim();
        }
        if (key.Length is < 16 or > 8192 || key.Any(char.IsControl)) throw Error("n8n_verification_not_configured");
        using var client = clients.CreateClient("agent-runtime");
        // VerifyAsync owns the single 10-second budget, including response body reads.
        // HttpClient.Timeout with ResponseHeadersRead would cover only the headers.
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            connection.Endpoint.TrimEnd('/') + "/api/v1/workflows/" + workflowId);
        request.Headers.Add("X-N8N-API-KEY", key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentEncoding.Count != 0
            || response.Content.Headers.ContentLength > MaximumBytes) throw Error("n8n_workflow_inspection_failed");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var bounded = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (bounded.Length + read > MaximumBytes) throw Error("n8n_workflow_inspection_failed");
            bounded.Write(buffer, 0, read);
        }
        using var document = JsonDocument.Parse(bounded.ToArray());
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id) || id.GetString() != workflowId
            || !root.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("activeVersion", out var published) || published.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("activeVersionId", out var version) || version.GetString() is not { Length: > 0 and <= 128 } versionId
            || !published.TryGetProperty("versionId", out var publishedId) || publishedId.GetString() != versionId)
            throw Error("n8n_published_workflow_required");
        // Compare published code/nodes/credentials/connections, not draft nodes or a claimed version string.
        var hash = DefinitionHash(published, root.GetProperty("settings"));
        if (hash != ExpectedHashFor(connection)) throw Error("n8n_workflow_definition_mismatch");
        return (hash, versionId);
    }

    public static string Binding(AgentRuntimeConnection connection)
    {
        using var config = JsonDocument.Parse(connection.ConfigurationJson);
        var json = JsonSerializer.SerializeToElement(new
        {
            connection.Id,
            connection.OwnerUserId,
            connection.Endpoint,
            connection.SecretVersion,
            connection.ConfigurationRevision,
            connection.ProtectedSecret,
            Configuration = config.RootElement,
        });
        return Hash(json);
    }

    private IConfigurationSection? Deployment(AgentRuntimeConnection connection)
    {
        if (N8nAsyncContract.IsAsync(connection)
            && !configuration.GetValue<bool>("AgentRuntimes:N8nAsync:Enabled")) return null;
        var matches = configuration.GetSection("AgentRuntimes:N8nVerification:Deployments").GetChildren()
            .Where(item => string.Equals(item["Endpoint"]?.TrimEnd('/'), connection.Endpoint.TrimEnd('/'), StringComparison.Ordinal))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string DefinitionHash(JsonElement definition, JsonElement? settings = null) => Hash(
        JsonSerializer.SerializeToElement(new
        {
            Nodes = definition.GetProperty("nodes"),
            Connections = definition.GetProperty("connections"),
            Settings = settings ?? definition.GetProperty("settings"),
        }));

    private static string Hash(JsonElement element)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WriteCanonical(writer, element);
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value); }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (var item in element.EnumerateArray()) WriteCanonical(writer, item); writer.WriteEndArray(); }
        else element.WriteTo(writer);
    }

    private static byte[] ReadTemplate()
    {
        using var stream = typeof(N8nWorkflowVerifier).Assembly.GetManifestResourceStream("AiControlCenter.N8nWorkflow.v1.json")!;
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); return buffer.ToArray();
    }
    private static string ReadExpectedHash()
    {
        using var document = JsonDocument.Parse(Template);
        return DefinitionHash(document.RootElement);
    }
    private static string ReadAsyncHash()
    {
        using var stream = typeof(N8nWorkflowVerifier).Assembly.GetManifestResourceStream("AiControlCenter.N8nWorkflow.async.v2.json")!;
        using var document = JsonDocument.Parse(stream);
        return DefinitionHash(document.RootElement);
    }
    internal static N8nExecutionControlException Error(string code) => new(code,
        "n8n controlled execution is not authorized or its published workflow could not be verified.");
}
