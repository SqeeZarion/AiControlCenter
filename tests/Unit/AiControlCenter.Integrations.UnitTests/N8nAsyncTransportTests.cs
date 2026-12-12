using System.Net;
using System.Text;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes;
using Microsoft.Extensions.Configuration;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class N8nAsyncTransportTests
{
    private const string Config = "{\"contract\":\"aicontrolcenter.n8n-async.v2\",\"webhookPath\":\"webhook/aicontrolcenter-agent-async-v2\"}";
    private const string Callback = "http://gateway:8080/api/orchestrator/v1/agent-runtime-callbacks/n8n/v2";
    private const string SyntheticSecret = "synthetic-jwt-key-0000000000000000000000000000";

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AsyncIsOptInAndRequiresPersistedBindingBeforeAnyHttp(bool enabled, bool binding)
    {
        var calls = 0;
        var adapter = Adapter(enabled, _ => { calls++; throw new InvalidOperationException("Unexpected dispatch."); });
        var connection = Connection();
        var request = Request(connection, binding);
        var result = await adapter.StartAsync(connection, SyntheticSecret, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptanceMustMatchServerBindingAndNeverCompletesExecution(bool mismatch)
    {
        var connection = Connection();
        var request = Request(connection, true);
        var calls = 0;
        var adapter = Adapter(true, message =>
        {
            calls++;
            using var body = JsonDocument.Parse(message.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(Callback, body.RootElement.GetProperty("callbackUrl").GetString());
            Assert.Equal(request.CallbackCorrelationId, body.RootElement.GetProperty("callbackCorrelationId").GetGuid());
            return new(HttpStatusCode.Accepted)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    contractVersion = N8nAsyncContract.Version,
                    callbackCorrelationId = mismatch ? Guid.NewGuid() : request.CallbackCorrelationId,
                    executionId = request.ExecutionId,
                    connectionId = connection.Id,
                    upstreamExecutionId = "42",
                    status = "accepted",
                    callbackKeyReference = request.CallbackKeyReference,
                    callbackKeyVersion = request.CallbackKeyVersion,
                }), Encoding.UTF8, "application/json"),
            };
        });
        var result = await adapter.StartAsync(connection, SyntheticSecret, request, default);
        Assert.Equal(mismatch ? AgentRuntimeExecutionState.Ambiguous : AgentRuntimeExecutionState.Submitted, result.State);
        Assert.Equal(!mismatch, result.AwaitingCallback);
        Assert.Null(result.Output);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TaskSuppliedCallbackUrlIsNotAccepted()
    {
        var adapter = Adapter(true, _ => throw new InvalidOperationException("Unexpected dispatch."));
        var connection = Connection();
        var result = await adapter.StartAsync(connection, SyntheticSecret,
            Request(connection, true) with { CallbackUrl = "http://untrusted/" }, default);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
    }

    private static N8nAgentRuntimeAdapter Adapter(bool enabled, Func<HttpRequestMessage, HttpResponseMessage> response) => new(
        new Factory(new Handler(response)), TimeProvider.System,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["AgentRuntimes:N8nAsync:Enabled"] = enabled.ToString(), ["AgentRuntimes:N8nAsync:CallbackUrl"] = Callback }).Build());
    private static AgentRuntimeConnection Connection() => AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(),
        AgentRuntimeKind.N8n, "Synthetic", "http://n8n:5678", null, null, Config, DateTimeOffset.UtcNow);
    private static AgentRuntimeStartRequest Request(AgentRuntimeConnection connection, bool binding) => new(connection.OwnerUserId,
        Guid.NewGuid(), 1, "operation", "correlation", "key", "synthetic", null, DateTimeOffset.UtcNow.AddMinutes(1),
        null, null, binding ? Guid.NewGuid() : null, binding ? Guid.NewGuid() : null, binding ? "synthetic-key" : null, binding ? 1 : null);
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => new(handler, false); }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(response(request));
    }
}
