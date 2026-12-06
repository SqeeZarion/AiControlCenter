using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace AiControlCenter.Services.IntegrationTests;

// Deliberately a protocol-v4 WSS DOUBLE, not a real OpenClaw runtime or model backend.
// The client uses the production WebSocket session/handshake/signing implementation.
internal sealed class OpenClawRecoveryWssFixture : IAsyncDisposable
{
    internal const string DnsName = "openclaw-recovery.fixture";
    internal const string Output = "OPENCLAW_WSS_RECOVERY_E2E_OK";
    private static readonly string[] Scopes = ["operator.read", "operator.write"];
    private static readonly string[] Methods = ["agent", "agent.wait"];
    private readonly X509Certificate2 certificate;
    private WebApplication app = null!;
    private int connections, agents, waits;
    private int agentConnection;
    internal string Endpoint { get; private set; } = string.Empty;
    internal string UpstreamId { get; } = "wss-fixture-" + Guid.NewGuid().ToString("N");
    internal string TurnId { get; } = "distinct-turn-" + Guid.NewGuid().ToString("N");
    internal string Configuration => JsonSerializer.Serialize(new { tlsSha256 = Convert.ToHexString(SHA256.HashData(certificate.RawData)) });
    internal OpenClawPairedMaterial Material { get; } = new()
    {
        PrivateSeedBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        DeviceToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
    };
    internal int Connections => Volatile.Read(ref connections);
    internal int Agents => Volatile.Read(ref agents);
    internal int Waits => Volatile.Read(ref waits);
    internal ConcurrentQueue<string> WaitedRunIds { get; } = new();
    internal ConcurrentQueue<int> WaitConnections { get; } = new();
    internal int AgentConnection => Volatile.Read(ref agentConnection);
    internal string? SessionKey { get; private set; }
    internal string? IdempotencyKey { get; private set; }
    internal string? InputHash { get; private set; }
    internal string? ClientFailureCategory;
    internal string? AuthMethodOverride;
    internal TaskCompletionSource FirstWait { get; } = Signal();
    internal TaskCompletionSource ReleaseTimeout { get; } = Signal();
    internal TaskCompletionSource SecondWait { get; } = Signal();
    internal TaskCompletionSource ReleaseTerminal { get; } = Signal();
    internal TaskCompletionSource<Exception> ProtocolFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal OpenClawRecoveryWssFixture()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + DnsName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName(DnsName);
        request.CertificateExtensions.Add(san.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // Give Windows Schannel its own usable key context; keep the identical pinned certificate.
        var pkcs12 = generated.Export(X509ContentType.Pfx);
        try { certificate = X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.Exportable); }
        finally { CryptographicOperations.ZeroMemory(pkcs12); }
    }

    internal async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear(); // Never inherit application-image Kestrel ports in this isolated WSS fixture.
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.Configuration[WebHostDefaults.ServerUrlsKey] = string.Empty;
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        app = builder.Build();
        app.UseWebSockets();
        app.Run(HandleAsync);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        Endpoint = $"https://{DnsName}:{new Uri(address).Port}";
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = Interlocked.Increment(ref connections);
        try
        {
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Send(socket, new { type = "event", @event = "connect.challenge", payload = new { nonce, ts = timestamp } }, context.RequestAborted);
            var hello = await Receive(socket, context.RequestAborted);
            Assert.Equal("connect", hello.GetProperty("method").GetString());
            var parameters = hello.GetProperty("params");
            Assert.Equal(4, parameters.GetProperty("minProtocol").GetInt32());
            Assert.Equal(4, parameters.GetProperty("maxProtocol").GetInt32());
            Assert.Equal("operator", parameters.GetProperty("role").GetString());
            Assert.Equal(Scopes, parameters.GetProperty("scopes").EnumerateArray().Select(v => v.GetString()).ToArray());
            Assert.Empty(parameters.GetProperty("caps").EnumerateArray());
            var auth = parameters.GetProperty("auth");
            var deviceTokenOnly = auth.TryGetProperty("deviceToken", out var explicitDeviceToken);
            var supplied = deviceTokenOnly ? explicitDeviceToken.GetString()! : auth.GetProperty("token").GetString()!;
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Material.DeviceToken), Encoding.UTF8.GetBytes(supplied)))
                throw new InvalidOperationException("Synthetic paired-device authentication failed.");
            var device = parameters.GetProperty("device");
            Assert.Equal(nonce, device.GetProperty("nonce").GetString());
            Assert.Equal(timestamp, device.GetProperty("signedAt").GetInt64());
            var publicKey = Decode(device.GetProperty("publicKey").GetString()!);
            var deviceId = Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();
            Assert.Equal(deviceId, device.GetProperty("id").GetString());
            var canonical = Encoding.UTF8.GetBytes(OpenClawDeviceProof.Canonical(deviceId, timestamp, Material.DeviceToken, nonce));
            var verifier = new Ed25519Signer(); verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            verifier.BlockUpdate(canonical, 0, canonical.Length);
            Assert.True(verifier.VerifySignature(Decode(device.GetProperty("signature").GetString()!)), "Device signature verification failed; material suppressed.");
            await Reply(socket, hello, new
            {
                type = "hello-ok",
                protocol = 4,
                auth = new { method = AuthMethodOverride ?? (deviceTokenOnly ? "device-token" : "token"), role = "operator", scopes = Material.Scopes },
                features = new { methods = Methods }
            }, context.RequestAborted);
            var request = await Receive(socket, context.RequestAborted);
            var method = request.GetProperty("method").GetString();
            if (method == "agent")
            {
                Assert.Equal(1, Interlocked.Increment(ref agents));
                Volatile.Write(ref agentConnection, connection);
                var input = request.GetProperty("params");
                SessionKey = input.GetProperty("sessionKey").GetString();
                IdempotencyKey = input.GetProperty("idempotencyKey").GetString();
                InputHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.GetProperty("message").GetString()!)));
                await Reply(socket, request, new { runId = UpstreamId, status = "accepted" }, context.RequestAborted);
            }
            else if (method == "agent.wait")
            {
                var id = request.GetProperty("params").GetProperty("runId").GetString()!;
                Assert.Equal(UpstreamId, id);
                WaitedRunIds.Enqueue(id); WaitConnections.Enqueue(connection);
                if (Interlocked.Increment(ref waits) == 1)
                {
                    FirstWait.TrySetResult();
                    await ReleaseTimeout.Task.WaitAsync(context.RequestAborted);
                    await Reply(socket, request, new { runId = id, status = "timeout" }, context.RequestAborted);
                }
                else
                {
                    SecondWait.TrySetResult();
                    await ReleaseTerminal.Task.WaitAsync(context.RequestAborted);
                    await Reply(socket, request, new
                    {
                        runId = id,
                        status = "ok",
                        terminalReceipt = new { runId = id, turnId = TurnId },
                        terminalReply = new { disposition = "visible", text = Output }
                    }, context.RequestAborted);
                }
            }
            else throw new InvalidOperationException("Unexpected WSS method; no alternative protocol is supported.");
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        catch (Exception error) { ProtocolFailure.TrySetResult(error); }
    }

    internal IOpenClawSessionFactory ClientFactory(AgentRuntimeEndpointPolicy policy) => new DnsBridge(this, policy);

    // Only fixture DNS is mapped to loopback. WSS URI/hostname, explicit pin, dates,
    // Ed25519 handshake and the entire protocol session remain intact. No ws/proxy fallback.
    private sealed class DnsBridge(OpenClawRecoveryWssFixture fixture, AgentRuntimeEndpointPolicy policy) : IOpenClawSessionFactory
    {
        public async Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken ct)
        {
            var endpoint = OpenClawEndpoint.Validate(connection, policy);
            Assert.Equal(fixture.Endpoint, connection.Endpoint);
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectCallback = async (context, token) =>
                {
                    Assert.Equal(DnsName, context.DnsEndPoint.Host);
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try { await socket.ConnectAsync(IPAddress.Loopback, new Uri(fixture.Endpoint).Port, token); return new NetworkStream(socket, true); }
                    catch { socket.Dispose(); throw; }
                },
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is not null
                && (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0
                && OpenClawCertificateDates.IsCurrent(cert)
                && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), endpoint.CertificateSha256!);
            var invoker = new HttpMessageInvoker(handler, true);
            var socketClient = new ClientWebSocket();
            var session = new OpenClawWebSocketSession(socketClient, invoker, new());
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await socketClient.ConnectAsync(endpoint.Uri, invoker, deadline.Token);
                await session.HandshakeAsync(material, deadline.Token);
                return session;
            }
            catch (Exception error)
            {
                var categories = new List<string>();
                for (Exception? current = error; current is not null; current = current.InnerException)
                    categories.Add(current.GetType().Name + "/" + current.HResult.ToString(CultureInfo.InvariantCulture)
                        + (current is HttpRequestException http ? "/" + http.HttpRequestError + "/" + http.StatusCode : string.Empty)
                        + (current is SocketException tcp ? "/" + tcp.SocketErrorCode : string.Empty));
                fixture.ClientFailureCategory = string.Join(" -> ", categories);
                await session.DisposeAsync(); throw;
            }
        }
    }

    private static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task Reply(WebSocket socket, JsonElement request, object payload, CancellationToken ct) =>
        Send(socket, new { type = "res", id = request.GetProperty("id").GetString(), ok = true, payload }, ct);
    private static async Task Send(WebSocket socket, object value, CancellationToken ct) =>
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, ct);
    private static async Task<JsonElement> Receive(WebSocket socket, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > 262144)
                throw new InvalidOperationException("Fixture WSS frame invalid or oversized.");
            data.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        using var json = JsonDocument.Parse(data.ToArray());
        return json.RootElement.Clone();
    }
    public async ValueTask DisposeAsync()
    {
        ReleaseTimeout.TrySetResult(); ReleaseTerminal.TrySetResult();
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
        certificate.Dispose();
    }
}
