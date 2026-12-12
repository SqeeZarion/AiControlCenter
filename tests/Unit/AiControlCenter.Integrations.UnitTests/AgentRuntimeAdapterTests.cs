using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class AgentRuntimeAdapterTests
{
    private const string N8nSigningSecret = "0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void EndpointPolicyAllowsOnlyExplicitHost()
    {
        var policy = new AgentRuntimeEndpointPolicy(new HashSet<string>(["hermes"], StringComparer.OrdinalIgnoreCase));
        policy.Validate("http://hermes:8642");
        Assert.Throws<ArgumentException>(() => policy.Validate("http://127.0.0.1:8642"));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://user:password@hermes")]
    [InlineData("http://hermes/#fragment")]
    [InlineData("http://hermes/?target=http://169.254.169.254")]
    [InlineData("http://hermes./")]
    [InlineData("http://xn--hrmes-90a/")]
    [InlineData("http://localhost/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f000001/")]
    [InlineData("http://0177.0.0.1/")]
    public void EndpointPolicyRejectsUnsafeUri(string endpoint)
    {
        var policy = new AgentRuntimeEndpointPolicy(new HashSet<string>(["hermes"]));
        Assert.Throws<ArgumentException>(() => policy.Validate(endpoint));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("169.254.169.254")]
    [InlineData("hermes.")]
    [InlineData("xn--hrmes-90a")]
    public void EndpointPolicyRejectsUnsafeConfiguredHost(string host)
    {
        Assert.Throws<ArgumentException>(() =>
            new AgentRuntimeEndpointPolicy(new HashSet<string>([host], StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task HermesCapabilitiesRequireAdvertisedRunSurface()
    {
        var adapter = Hermes("{" + "\"features\":{\"run_submission\":true,\"run_status\":true,\"run_stop\":true}}", HttpStatusCode.OK);
        var capabilities = await adapter.GetCapabilitiesAsync(Connection(AgentRuntimeKind.Hermes), "secret", default);
        Assert.False(capabilities.VerifiedContract);
        Assert.True(capabilities.Experimental);
        Assert.True(capabilities.SupportsStart);
        Assert.True(capabilities.SupportsCancel);
    }

    [Fact]
    public async Task HermesCapabilitiesUsesConfiguredBearerCredential()
    {
        AuthenticationHeaderValue? authorization = null;
        var factory = new Factory(new Handler(request =>
        {
            authorization = request.Headers.Authorization;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"features\":{\"run_submission\":true,\"run_status\":true,\"run_stop\":true}}",
                    Encoding.UTF8, "application/json"),
            };
        }));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);

        var capabilities = await adapter.GetCapabilitiesAsync(
            Connection(AgentRuntimeKind.Hermes), "write-only-secret", default);

        Assert.False(capabilities.VerifiedContract);
        Assert.Equal("Bearer", authorization?.Scheme);
        Assert.Equal("write-only-secret", authorization?.Parameter);
    }

    [Fact]
    public async Task HermesStartSendsStableIdempotencyAndBearerSecret()
    {
        HttpRequestMessage? observed = null;
        var factory = new Factory(new Handler(request =>
        {
            observed = request;
            return new(HttpStatusCode.Accepted) { Content = new StringContent("{\"run_id\":\"run-1\",\"status\":\"started\"}", Encoding.UTF8, "application/json") };
        }));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);
        var result = await adapter.StartAsync(Connection(AgentRuntimeKind.Hermes), "secret-value", Request(), default);
        Assert.Equal(AgentRuntimeDispatchEvidence.TransportAccepted, result.DispatchEvidence);
        Assert.Equal("run-1", result.ExternalExecutionId);
        Assert.Equal("idempotency", observed!.Headers.GetValues("Idempotency-Key").Single());
        Assert.Equal("Bearer", observed.Headers.Authorization?.Scheme);
    }

    [Fact]
    public async Task HermesAcceptedWithoutRunIdIsAmbiguous()
    {
        var factory = new Factory(new Handler(_ => new(HttpStatusCode.Accepted)
        { Content = new StringContent("{}", Encoding.UTF8, "application/json") }));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);
        var result = await adapter.StartAsync(Connection(AgentRuntimeKind.Hermes), null, Request(), default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
    }

    [Fact]
    public async Task HermesUnknownRunStatusIsAmbiguous()
    {
        var factory = new Factory(new Handler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":\"unknown\"}", Encoding.UTF8, "application/json"),
        }));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);

        var result = await adapter.GetStatusAsync(
            Connection(AgentRuntimeKind.Hermes), "secret", "run-1", default);

        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal("hermes_run_outcome_unknown", result.SafeErrorCode);
    }

    [Fact]
    public async Task HermesAcceptedStopIsPolledUntilTerminalState()
    {
        var factory = new Factory(new Handler(_ => new(HttpStatusCode.Accepted)
        {
            Content = new StringContent("{\"status\":\"stopping\"}", Encoding.UTF8, "application/json"),
        }));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);

        var result = await adapter.CancelAsync(
            Connection(AgentRuntimeKind.Hermes), "secret", "run-1", "cancel-key", default);

        Assert.Equal(AgentRuntimeExecutionState.Running, result.State);
        Assert.NotNull(result.NextPollAt);
    }

    [Fact]
    public async Task HermesCancellationUsesStableIdempotencyKey()
    {
        string? observedKey = null;
        var factory = new Factory(new Handler(request =>
        {
            observedKey = request.Headers.GetValues("Idempotency-Key").Single();
            return new(HttpStatusCode.Accepted)
            {
                Content = new StringContent("{\"status\":\"stopping\"}", Encoding.UTF8,
                    "application/json"),
            };
        }));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);

        var result = await adapter.CancelAsync(Connection(AgentRuntimeKind.Hermes), "secret",
            "run-1", "cancel-stable-key", default);

        Assert.Equal("cancel-stable-key", observedKey);
        Assert.Equal(AgentRuntimeExecutionState.Running, result.State);
    }

    [Fact]
    public async Task N8nUnverifiedWorkflowIsFailClosed()
    {
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ => new(HttpStatusCode.OK))), TimeProvider.System);
        var capabilities = await adapter.GetCapabilitiesAsync(Connection(AgentRuntimeKind.N8n), null, default);
        Assert.False(capabilities.VerifiedContract);
        Assert.False(capabilities.SupportsStart);
    }

    [Fact]
    public async Task N8nConfiguredWebhookDoesNotClaimVerifiedOrDurableIdempotency()
    {
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ =>
            throw new InvalidOperationException("Capability inspection must not dispatch."))), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}");

        var capabilities = await adapter.GetCapabilitiesAsync(connection, N8nSigningSecret, default);

        Assert.False(capabilities.VerifiedContract);
        Assert.False(capabilities.SupportsIdempotency);
    }

    [Fact]
    public async Task N8nAnonymousHealthProbeDoesNotSendWriteOnlySigningSecret()
    {
        AuthenticationHeaderValue? authorization = null;
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(request =>
        {
            authorization = request.Headers.Authorization;
            Assert.Equal("/healthz", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK);
        })), TimeProvider.System);

        var health = await adapter.GetHealthAsync(Connection(AgentRuntimeKind.N8n), N8nSigningSecret, default);

        Assert.True(health.Healthy);
        Assert.Null(authorization);
    }

    [Fact]
    public async Task N8nVerifiedWorkflowUsesVersionedBoundedEnvelopeAndUpstreamExecutionId()
    {
        JsonElement sent = default;
        AuthenticationHeaderValue? authorization = null;
        var signingSecret = N8nSigningSecret;
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(request =>
        {
            authorization = request.Headers.Authorization;
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            sent = body.RootElement.Clone();
            var response = JsonSerializer.Serialize(new
            {
                contractVersion = sent.GetProperty("contractVersion").GetString(),
                correlationId = sent.GetProperty("correlationId").GetString(),
                idempotencyKey = sent.GetProperty("idempotencyKey").GetString(),
                runtimeConnectionReference = sent.GetProperty("runtimeConnectionReference").GetString(),
                executionId = "n8n-execution-42",
                status = "succeeded",
                output = "deterministic-result",
                workflowVersion = "1.0.0",
            });
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json"),
            };
        })), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/agent\"}");

        var result = await adapter.StartAsync(connection, signingSecret, Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Succeeded, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.TransportAccepted, result.DispatchEvidence);
        Assert.Equal("n8n-execution-42", result.ExternalExecutionId);
        Assert.Equal("deterministic-result", result.Output);
        Assert.Equal("Bearer", authorization?.Scheme);
        Assert.NotEqual(signingSecret, authorization?.Parameter);
        var jwt = authorization!.Parameter!.Split('.');
        Assert.Equal(3, jwt.Length);
        using (var header = JsonDocument.Parse(Base64UrlDecode(jwt[0])))
            Assert.Equal("HS256", header.RootElement.GetProperty("alg").GetString());
        using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingSecret)))
            Assert.True(CryptographicOperations.FixedTimeEquals(
                hmac.ComputeHash(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}")), Base64UrlDecode(jwt[2])));
        using (var payload = JsonDocument.Parse(Base64UrlDecode(jwt[1])))
        {
            Assert.Equal("AiControlCenter.Integrations", payload.RootElement.GetProperty("iss").GetString());
            Assert.Equal("AiControlCenter.N8n", payload.RootElement.GetProperty("aud").GetString());
            Assert.Equal(32, payload.RootElement.GetProperty("sub").GetString()!.Length);
            Assert.True(payload.RootElement.GetProperty("exp").GetInt64()
                > payload.RootElement.GetProperty("iat").GetInt64());
        }
        Assert.Equal("aicontrolcenter.n8n-webhook.v1", sent.GetProperty("contractVersion").GetString());
        Assert.Equal("correlation", sent.GetProperty("correlationId").GetString());
        Assert.Equal("idempotency", sent.GetProperty("idempotencyKey").GetString());
        Assert.Equal(32, sent.GetProperty("runtimeConnectionReference").GetString()!.Length);
        Assert.False(sent.TryGetProperty("runId", out _));
        Assert.False(sent.TryGetProperty("ownerUserId", out _));
        Assert.False(sent.TryGetProperty("systemPrompt", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short")]
    public async Task N8nRequiresBoundedWriteOnlyJwtSigningSecret(string? secret)
    {
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ =>
            throw new InvalidOperationException("Transport must not be called."))), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/agent\"}");

        var result = await adapter.StartAsync(connection, secret, Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("n8n_authentication_not_configured", result.SafeErrorCode);
    }

    [Fact]
    public async Task N8nContractVersionRejectionIsTypedAndPreservesUpstreamExecutionId()
    {
        var content = new StringContent(
            "{\"contractVersion\":\"aicontrolcenter.n8n-webhook.v1\",\"executionId\":\"84\",\"status\":\"failed\",\"errorCode\":\"contract_version_unsupported\"}",
            Encoding.UTF8, "application/json");
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ =>
            new(HttpStatusCode.UnprocessableEntity) { Content = content })), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/agent\"}");

        var result = await adapter.StartAsync(connection, N8nSigningSecret, Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.TransportAccepted, result.DispatchEvidence);
        Assert.Equal("84", result.ExternalExecutionId);
        Assert.Equal("n8n_contract_version_rejected", result.SafeErrorCode);
    }

    [Fact]
    public async Task N8nVerifiedContractRequiresExecutionId()
    {
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ => new(HttpStatusCode.OK)
        { Content = new StringContent("{}", Encoding.UTF8, "application/json") })), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/agent\"}");
        var result = await adapter.StartAsync(connection, N8nSigningSecret, Request(), default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
    }

    [Fact]
    public async Task N8nSynchronousContractFailsClosedWithoutTerminalOutput()
    {
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ => new(HttpStatusCode.OK)
        { Content = new StringContent("{\"executionId\":\"42\"}", Encoding.UTF8, "application/json") })), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/agent\"}");

        var result = await adapter.StartAsync(connection, N8nSigningSecret, Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal("n8n_result_missing", result.SafeErrorCode);
    }

    [Theory]
    [InlineData("https://attacker.invalid/webhook")]
    [InlineData("//attacker.invalid/webhook")]
    [InlineData("webhook\\agent")]
    public async Task N8nWebhookPathCannotOverrideAllowlistedEndpoint(string webhookPath)
    {
        var calls = 0;
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ =>
        {
            calls++;
            return new(HttpStatusCode.OK);
        })), TimeProvider.System);
        var configuration = JsonSerializer.Serialize(new
        {
            contract = "aicontrolcenter.n8n-webhook.v1",
            webhookPath,
        });
        var connection = Connection(AgentRuntimeKind.N8n, configuration);

        var result = await adapter.StartAsync(connection, N8nSigningSecret, Request(), default);

        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("n8n_webhook_not_configured", result.SafeErrorCode);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task OpenClawIsExplicitlyUnsupportedUntilWebSocketTransportExists()
    {
        var adapter = new OpenClawAgentRuntimeAdapter();
        var capabilities = await adapter.GetCapabilitiesAsync(Connection(AgentRuntimeKind.OpenClaw), null, default);
        Assert.False(capabilities.VerifiedContract);
        Assert.Contains("WebSocket", capabilities.SafeReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HermesAuthenticationFailureIsTypedBeforeExecution()
    {
        var factory = new Factory(new Handler(_ => new(HttpStatusCode.Forbidden)));
        var adapter = new HermesAgentRuntimeAdapter(factory, TimeProvider.System);
        var result = await adapter.StartAsync(Connection(AgentRuntimeKind.Hermes), "secret", Request(), default);
        Assert.Equal("runtime_authentication_failed", result.SafeErrorCode);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
    }

    [Fact]
    public async Task HermesServerErrorAfterSubmissionBoundaryIsAmbiguous()
    {
        var adapter = Hermes("{}", HttpStatusCode.InternalServerError);

        var result = await adapter.StartAsync(
            Connection(AgentRuntimeKind.Hermes), "secret", Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
    }

    [Fact]
    public async Task N8nServerErrorAfterWebhookBoundaryIsAmbiguous()
    {
        var adapter = new N8nAgentRuntimeAdapter(new Factory(new Handler(_ =>
            new(HttpStatusCode.InternalServerError))), TimeProvider.System);
        var connection = Connection(AgentRuntimeKind.N8n,
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/agent\"}");

        var result = await adapter.StartAsync(connection, N8nSigningSecret, Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
    }

    [Fact]
    public async Task CompressedRuntimeResponseIsBoundedAfterDecompression()
    {
        var json = JsonSerializer.Serialize(new
        {
            run_id = "must-not-be-read",
            padding = new string('x', 1_048_576),
        });
        var content = new ByteArrayContent(Compress(json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        var adapter = new HermesAgentRuntimeAdapter(new Factory(new Handler(_ =>
            new(HttpStatusCode.Accepted) { Content = content })), TimeProvider.System);

        var result = await adapter.StartAsync(
            Connection(AgentRuntimeKind.Hermes), null, Request(), default);

        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal("hermes_run_id_missing", result.SafeErrorCode);
        Assert.Null(result.ExternalExecutionId);
    }

    [Fact]
    public async Task HermesRedirectIsNotFollowedByAdapter()
    {
        var calls = 0;
        var adapter = new HermesAgentRuntimeAdapter(new Factory(new Handler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return response;
        })), TimeProvider.System);

        var result = await adapter.StartAsync(
            Connection(AgentRuntimeKind.Hermes), null, Request(), default);

        Assert.Equal(1, calls);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("runtime_request_rejected", result.SafeErrorCode);
    }

    [Fact]
    public async Task HealthProbeDoesNotCreateRuntimeExecution()
    {
        var observed = new List<(HttpMethod Method, string Path)>();
        var adapter = new HermesAgentRuntimeAdapter(new Factory(new Handler(request =>
        {
            observed.Add((request.Method, request.RequestUri!.AbsolutePath));
            return new(HttpStatusCode.OK);
        })), TimeProvider.System);

        var health = await adapter.GetHealthAsync(
            Connection(AgentRuntimeKind.Hermes), null, default);

        Assert.True(health.Healthy);
        Assert.Equal([(HttpMethod.Get, "/v1/health")], observed);
    }

    [Fact]
    public async Task OversizedTerminalResultFailsClosed()
    {
        var response = JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new string('x', 4_001),
        });
        var adapter = Hermes(response, HttpStatusCode.OK);

        var result = await adapter.GetStatusAsync(
            Connection(AgentRuntimeKind.Hermes), null, "run-1", default);

        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal("runtime_result_too_large", result.SafeErrorCode);
        Assert.Null(result.Output);
    }

    private static HermesAgentRuntimeAdapter Hermes(string json, HttpStatusCode status) => new(
        new Factory(new Handler(_ => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") })),
        TimeProvider.System);
    private static AgentRuntimeConnection Connection(AgentRuntimeKind kind, string config = "{}") =>
        AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), kind, "Runtime", "http://runtime:8080",
            null, null, config, DateTimeOffset.UtcNow);
    private static AgentRuntimeStartRequest Request() => new(Guid.NewGuid(), Guid.NewGuid(), 1,
        "operation", "correlation", "idempotency", "input", "system", DateTimeOffset.UtcNow.AddMinutes(1), null, null);

    private static byte[] Compress(string value)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var writer = new StreamWriter(gzip, Encoding.UTF8))
            writer.Write(value);
        return output.ToArray();
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response(request));
    }
}
