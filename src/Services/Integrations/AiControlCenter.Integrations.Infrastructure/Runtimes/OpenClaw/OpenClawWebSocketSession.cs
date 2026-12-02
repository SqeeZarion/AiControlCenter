using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

// Intentionally not an IAgentRuntimeAdapter, and not registered in the production dispatch registry.
internal sealed class OpenClawWebSocketSessionFactory(AgentRuntimeEndpointPolicy policy, OpenClawTransportOptions options)
    : IOpenClawSessionFactory
{
    public async Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material,
        CancellationToken cancellationToken)
    {
        options.Validate();
        var endpoint = OpenClawEndpoint.Validate(connection, policy);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.ConnectTimeout,
        };
        if (endpoint.CertificateSha256 is { } pin)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is not null
                && (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0
                && OpenClawCertificateDates.IsCurrent(cert)
                && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), pin);
        var invoker = new HttpMessageInvoker(handler, disposeHandler: true);
        var socket = new ClientWebSocket(); // No compression, proxy, redirect or plaintext fallback.
        var session = new OpenClawWebSocketSession(socket, invoker, options);
        try
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(options.ConnectTimeout);
                await socket.ConnectAsync(endpoint.Uri, invoker, deadline.Token);
            }
            await session.HandshakeAsync(material, cancellationToken);
            return session;
        }
        catch (OpenClawTransportException) { await session.DisposeAsync(); throw; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { await session.DisposeAsync(); throw; }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or OperationCanceledException or CryptographicException)
        { await session.DisposeAsync(); throw new OpenClawTransportException("openclaw_connection_unavailable"); }
    }
}

internal static class OpenClawCertificateDates
{
    internal static bool IsCurrent(X509Certificate cert)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime();
    }
}

internal sealed class OpenClawWebSocketSession(ClientWebSocket socket, HttpMessageInvoker invoker, OpenClawTransportOptions options)
    : IOpenClawSession
{
    private static readonly string[] Scopes = ["operator.read", "operator.write"];
    private static readonly string[] NoCaps = [];
    private bool busy;
    internal async Task HandshakeAsync(OpenClawPairedMaterial material, CancellationToken caller)
    {
        OpenClawCredentialStore.ValidateMaterial(material);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(options.HandshakeTimeout);
        try
        {
            var challenge = await ReceiveAsync(deadline.Token);
            if (OpenClawProtocol.Text(challenge, "type") != "event" || OpenClawProtocol.Text(challenge, "event") != "connect.challenge"
                || !challenge.TryGetProperty("payload", out var payload)
                || OpenClawProtocol.Text(payload, "nonce") is not { Length: > 0 and <= 1024 } nonce
                || !payload.TryGetProperty("ts", out var ts) || !ts.TryGetInt64(out var signedAt) || signedAt < 0)
                throw new OpenClawTransportException("openclaw_challenge_invalid");
            var seed = Convert.FromBase64String(material.PrivateSeedBase64);
            JsonElement hello;
            try
            {
                var deviceId = OpenClawDeviceProof.DeviceId(seed);
                hello = await RpcCoreAsync("connect", new
                {
                    minProtocol = 4, maxProtocol = 4,
                    client = new { id = "gateway-client", version = "2026.11.3", platform = "linux", mode = "backend", deviceFamily = "server" },
                    role = "operator", scopes = Scopes, caps = NoCaps,
                    auth = new Dictionary<string, string> { [material.DeviceTokenOnly ? "deviceToken" : "token"] = material.DeviceToken },
                    device = new { id = deviceId, publicKey = OpenClawDeviceProof.Base64Url(OpenClawDeviceProof.PublicKey(seed)),
                        signature = OpenClawDeviceProof.Sign(seed, OpenClawDeviceProof.Canonical(deviceId, signedAt, material.DeviceToken, nonce)),
                        signedAt, nonce },
                }, deadline.Token);
            }
            finally { CryptographicOperations.ZeroMemory(seed); }
            if (OpenClawProtocol.Text(hello, "type") != "hello-ok" || !hello.TryGetProperty("protocol", out var protocol)
                || !protocol.TryGetInt32(out var version) || version != 4 || !hello.TryGetProperty("auth", out var auth)
                || OpenClawProtocol.Text(auth, "role") != "operator" || !auth.TryGetProperty("scopes", out var scopes)
                || material.DeviceTokenOnly && OpenClawProtocol.Text(auth, "method") != "device-token"
                || scopes.ValueKind != JsonValueKind.Array
                || !scopes.EnumerateArray().Select(x => x.GetString()).Order().SequenceEqual(Scopes)
                || !hello.TryGetProperty("features", out var features) || !features.TryGetProperty("methods", out var methods)
                || methods.ValueKind != JsonValueKind.Array || !methods.EnumerateArray().Any(x => x.GetString() == "agent")
                || !methods.EnumerateArray().Any(x => x.GetString() == "agent.wait"))
                throw new OpenClawTransportException("openclaw_handshake_rejected");
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new OpenClawTransportException("openclaw_handshake_timeout"); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        { throw new OpenClawTransportException("openclaw_handshake_invalid"); }
    }

    public async Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken cancellationToken,
        OpenClawSystemInstructions? instructions = null)
    {
        var payload = await RpcAsync("agent", (instructions ?? OpenClawSystemInstructions.None).AgentParameters(request), cancellationToken);
        if (OpenClawProtocol.Text(payload, "status") != "accepted"
            || OpenClawProtocol.Text(payload, "runId") is not { Length: > 0 and <= 256 } runId)
            throw new OpenClawTransportException("openclaw_acceptance_invalid");
        return new(runId);
    }
    public async Task<OpenClawObservation> WaitAsync(string runId, string? expectedTurnId, CancellationToken cancellationToken) =>
        OpenClawProtocol.Observe(await RpcAsync("agent.wait", new { runId, timeoutMs = options.WaitMilliseconds }, cancellationToken),
            runId, expectedTurnId, DateTimeOffset.UtcNow.AddSeconds(1));

    private async Task<JsonElement> RpcAsync(string method, object parameters, CancellationToken caller)
    {
        if (busy) throw new OpenClawTransportException("openclaw_concurrent_socket_use");
        busy = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(options.ReadTimeout);
        try { return await RpcCoreAsync(method, parameters, deadline.Token); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new OpenClawTransportException("openclaw_rpc_timeout"); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or WebSocketException)
        { throw new OpenClawTransportException("openclaw_protocol_unavailable"); }
        finally { busy = false; }
    }
    private async Task<JsonElement> RpcCoreAsync(string method, object parameters, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "req", id, method, @params = parameters });
        if (bytes.Length > options.MaxMessageBytes) throw new OpenClawTransportException("openclaw_message_too_large");
        try { await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        for (var i = 0; i < 256; i++)
        {
            var frame = await ReceiveAsync(ct);
            if (OpenClawProtocol.Text(frame, "type") != "res" || OpenClawProtocol.Text(frame, "id") != id) continue;
            if (!frame.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                throw new OpenClawTransportException("openclaw_rpc_rejected"); // Never return remote error/message.
            if (!frame.TryGetProperty("payload", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new OpenClawTransportException("openclaw_rpc_invalid");
            return result.Clone();
        }
        throw new OpenClawTransportException("openclaw_event_limit");
    }
    private async Task<JsonElement> ReceiveAsync(CancellationToken ct)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType != WebSocketMessageType.Text) throw new OpenClawTransportException("openclaw_frame_invalid");
                if (message.Length + result.Count > options.MaxMessageBytes) throw new OpenClawTransportException("openclaw_message_too_large");
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length), new JsonDocumentOptions { MaxDepth = 32 });
            return json.RootElement.Clone();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); CryptographicOperations.ZeroMemory(message.GetBuffer()); }
    }
    public ValueTask DisposeAsync()
    {
        socket.Abort(); socket.Dispose(); invoker.Dispose(); // Abort cannot hang awaiting a remote close handshake.
        return ValueTask.CompletedTask;
    }
}
