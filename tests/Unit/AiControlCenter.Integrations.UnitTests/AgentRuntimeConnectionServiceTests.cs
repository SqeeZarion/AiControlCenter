using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class AgentRuntimeConnectionServiceTests
{
    [Fact]
    public async Task ConcurrentN8nDispatchesWithSameKeyAreBlockedBeforeUpstreamEvenForLegacyHealthyConnection()
    {
        var owner = Guid.NewGuid();
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), owner, AgentRuntimeKind.N8n,
            "n8n", "http://n8n:5678", "protected", "sha256:masked",
            "{\"contract\":\"aicontrolcenter.n8n-webhook.v1\",\"webhookPath\":\"webhook/aicontrolcenter-agent-v1\"}", DateTimeOffset.UtcNow);
        connection.MarkHealth(AgentRuntimeConnectionStatus.Healthy, null, null, DateTimeOffset.UtcNow);
        var factory = new CountingHttpFactory();
        var service = CreateService(connection, new N8nAgentRuntimeAdapter(factory, TimeProvider.System),
            new RejectingProtector("0123456789abcdef0123456789abcdef"));
        var request = new AgentRuntimeStartRequest(owner, Guid.NewGuid(), 1, "operation", "correlation",
            "same-idempotency-key", "deterministic echo", null, DateTimeOffset.UtcNow.AddMinutes(1), null, null);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            {
                var resolved = await service.ResolveAsync(owner, connection.Id, AgentRuntimeKind.N8n, default);
                await resolved.Adapter.StartAsync(resolved.Connection, resolved.Secret, request, default);
            });
        })).ToArray();
        gate.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(0, factory.CallCount);
        var dto = Assert.Single(await service.ListAsync(owner, default));
        Assert.Equal(AgentRuntimeConnectionStatus.Experimental, dto.Status);
        Assert.False(dto.Capabilities.VerifiedContract);
        Assert.False(dto.Capabilities.SupportsIdempotency);
        Assert.True(dto.Capabilities.Experimental);
        var json = System.Text.Json.JsonSerializer.Serialize(dto);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", json);
        Assert.DoesNotContain("protected", json);
    }

    [Fact]
    public async Task ForeignOwnerCannotValidateOrResolveRuntimeConnection()
    {
        var owner = Guid.NewGuid();
        var foreignOwner = Guid.NewGuid();
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), owner, AgentRuntimeKind.Hermes,
            "Hermes", "http://hermes:8642", "protected-secret", "sha256:fingerprint", "{}",
            DateTimeOffset.UtcNow);
        var adapter = new CountingAdapter();
        var protector = new RejectingProtector();
        var service = CreateService(connection, adapter, protector);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.ValidateAsync(foreignOwner, connection.Id, CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.ResolveAsync(foreignOwner, connection.Id, AgentRuntimeKind.Hermes,
                CancellationToken.None));

        Assert.Equal(0, adapter.CallCount);
        Assert.Equal(0, protector.UnprotectRuntimeCalls);
    }

    [Fact]
    public async Task PersistedEndpointIsRevalidatedBeforeSecretOrNetworkAccess()
    {
        var owner = Guid.NewGuid();
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), owner, AgentRuntimeKind.Hermes,
            "Legacy unsafe endpoint", "http://localhost:8642", "protected-secret",
            "sha256:fingerprint", "{}", DateTimeOffset.UtcNow);
        var adapter = new CountingAdapter();
        var protector = new RejectingProtector();
        var service = CreateService(connection, adapter, protector);

        var listed = Assert.Single(await service.ListAsync(owner, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(
            owner, connection.Id, AgentRuntimeKind.Hermes, CancellationToken.None));

        Assert.Equal(AgentRuntimeConnectionStatus.Unavailable, listed.Status);
        Assert.Equal("runtime_endpoint_policy_rejected", listed.LastSafeErrorCode);
        Assert.Equal(0, adapter.CallCount);
        Assert.Equal(0, protector.UnprotectRuntimeCalls);
    }

    private static AgentRuntimeConnectionService CreateService(AgentRuntimeConnection connection,
        IAgentRuntimeAdapter adapter, IProviderCredentialProtector protector) => new(
        new Repository(connection), [adapter], protector, new UnitOfWork(), TimeProvider.System,
        new AgentRuntimeEndpointPolicy(new HashSet<string>(["hermes", "n8n"],
            StringComparer.OrdinalIgnoreCase)));

    private sealed class Repository(AgentRuntimeConnection connection) : IAgentRuntimeConnectionRepository
    {
        public Task<IReadOnlyCollection<AgentRuntimeConnection>> ListAsync(Guid ownerUserId,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<AgentRuntimeConnection>>(
            connection.OwnerUserId == ownerUserId ? [connection] : []);

        public Task<AgentRuntimeConnection?> GetAsync(Guid id, Guid ownerUserId, bool tracking,
            CancellationToken cancellationToken) => Task.FromResult(
            connection.Id == id && connection.OwnerUserId == ownerUserId ? connection : null);

        public void Add(AgentRuntimeConnection item) => throw new NotSupportedException();
    }

    private sealed class CountingAdapter : IAgentRuntimeAdapter
    {
        public int CallCount { get; private set; }
        public AgentRuntimeKind RuntimeType => AgentRuntimeKind.Hermes;

        public Task<AgentRuntimeCapabilities> GetCapabilitiesAsync(AgentRuntimeConnection connection,
            string? secret, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new AgentRuntimeCapabilities(true, true, true, true, true,
                false, true, "Hermes", string.Empty));
        }

        public Task<AgentRuntimeHealth> GetHealthAsync(AgentRuntimeConnection connection, string? secret,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new AgentRuntimeHealth(true, "healthy", null,
                DateTimeOffset.UtcNow));
        }

        public Task<AgentRuntimeStartResult> StartAsync(AgentRuntimeConnection connection, string? secret,
            AgentRuntimeStartRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentRuntimeStatusResult> GetStatusAsync(AgentRuntimeConnection connection, string? secret,
            string externalExecutionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentRuntimeStatusResult> CancelAsync(AgentRuntimeConnection connection, string? secret,
            string externalExecutionId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RejectingProtector(string? testSecret = null) : IProviderCredentialProtector
    {
        public int UnprotectRuntimeCalls { get; private set; }
        public string ProtectCredential(string credential, ProviderCredentialProtectionContext context) =>
            throw new NotSupportedException();
        public string UnprotectCredential(string protectedCredential,
            ProviderCredentialProtectionContext context) => throw new NotSupportedException();
        public string ProtectOAuthVerifier(string verifier, OAuthVerifierProtectionContext context) =>
            throw new NotSupportedException();
        public string UnprotectOAuthVerifier(string protectedVerifier,
            OAuthVerifierProtectionContext context) => throw new NotSupportedException();
        public string Fingerprint(string credential) => throw new NotSupportedException();
        public string ProtectRuntimeSecret(string secret, RuntimeSecretProtectionContext context) =>
            throw new NotSupportedException();
        public string UnprotectRuntimeSecret(string protectedSecret, RuntimeSecretProtectionContext context)
        {
            UnprotectRuntimeCalls++;
            if (testSecret is not null) return testSecret;
            throw new Xunit.Sdk.XunitException("A foreign runtime secret must not be decrypted.");
        }
    }

    private sealed class CountingHttpFactory : HttpMessageHandler, IHttpClientFactory
    {
        private int calls;
        public int CallCount => calls;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("{}") });
        }
    }

    private sealed class UnitOfWork : IIntegrationsUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
