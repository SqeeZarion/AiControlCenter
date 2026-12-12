using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal sealed record OpenClawEndpoint(Uri Uri, byte[]? CertificateSha256, string Hash)
{
    internal static string ConfigurationHash(AgentRuntimeConnection connection) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            connection.Endpoint + "\n" + connection.ConfigurationJson + "\n" + connection.ConfigurationRevision)));
    public static OpenClawEndpoint Validate(AgentRuntimeConnection connection, AgentRuntimeEndpointPolicy policy)
    {
        try
        {
            policy.Validate(connection.Endpoint);
            var endpoint = new Uri(connection.Endpoint);
            if (endpoint.Scheme != "https" || connection.RuntimeType != AgentRuntimeKind.OpenClaw
                || connection.Status == AgentRuntimeConnectionStatus.Revoked)
                throw new OpenClawTransportException("openclaw_endpoint_rejected");
            using var config = JsonDocument.Parse(connection.ConfigurationJson);
            if (config.RootElement.TryGetProperty("contractVersion", out _))
            {
                var profile = OpenClawProfileConfiguration.Parse(connection.ConfigurationJson);
                return new(new UriBuilder(endpoint) { Scheme = "wss", Port = endpoint.Port }.Uri,
                    profile.TlsSha256 is null ? null : Convert.FromHexString(profile.TlsSha256), ConfigurationHash(connection));
            }
            if (config.RootElement.ValueKind != JsonValueKind.Object
                || config.RootElement.EnumerateObject().Any(p => p.Name != "tlsSha256"))
                throw new OpenClawTransportException("openclaw_configuration_invalid");
            byte[]? pin = null;
            if (config.RootElement.TryGetProperty("tlsSha256", out var element))
            {
                var text = element.GetString();
                if (text?.Length != 64 || !text.All(Uri.IsHexDigit))
                    throw new OpenClawTransportException("openclaw_tls_pin_invalid");
                pin = Convert.FromHexString(text);
            }
            return new(new UriBuilder(endpoint) { Scheme = "wss", Port = endpoint.Port }.Uri, pin, ConfigurationHash(connection));
        }
        catch (OpenClawTransportException) { throw; }
        catch (Exception e) when (e is ArgumentException or JsonException or InvalidOperationException)
        { throw new OpenClawTransportException("openclaw_endpoint_rejected"); }
    }
}
