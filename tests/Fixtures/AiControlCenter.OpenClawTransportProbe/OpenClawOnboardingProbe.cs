using System.Net.Http.Json;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class OpenClawOnboardingProbe
{
    internal static async Task<int> RunAsync(ServiceProvider provider, AgentRuntimeConnection connection,
        OpenClawPairedMaterial paired, string pin, AgentRuntimeEndpointPolicy policy, JsonElement settings, CancellationToken ct)
    {
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var protector = provider.GetRequiredService<IProviderCredentialProtector>();
        var credentials = new OpenClawCredentialStore(scopes, protector, policy);
        var sessions = new Handshakes(new OpenClawWebSocketSessionFactory(policy, new()));
        OpenClawConnectionManagement Management() => new(scopes, policy, protector, credentials, sessions,
            TimeProvider.System, new());
        var configuration = new OpenClawProfileConfiguration(OpenClawProfileConfiguration.Contract, 4, "main",
            "AdditionalSystemInstructions", "PinnedCertificate", pin);
        var profile = await Management().SetProfileAsync(connection.OwnerUserId, connection.Id,
            new(connection.Endpoint, configuration, connection.Version), ct);
        var imported = await Management().ImportAsync(connection.OwnerUserId, connection.Id,
            new(paired.PrivateSeedBase64, paired.DeviceToken, profile.ProfileRevision), ct);
        var reconnected = await Management().VerifyStoredAsync(connection.OwnerUserId, connection.Id, ct);
        Require(imported.CredentialsMatchProfile && reconnected.CredentialsMatchProfile && reconnected.CredentialVersion == 1,
            "onboarding_not_persisted");
        Require(!reconnected.SupportsStart && !reconnected.VerifiedContract, "execution_gate_changed");
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var saved = await db.Set<OpenClawDeviceCredential>().AsNoTracking().SingleAsync(ct);
        Require(saved.ProfileRevision == profile.ProfileRevision && saved.ProtectedMaterial != paired.DeviceToken
            && !saved.ProtectedMaterial.Contains(paired.DeviceToken, StringComparison.Ordinal)
            && !saved.ProtectedMaterial.Contains(paired.PrivateSeedBase64, StringComparison.Ordinal), "credential_storage_not_protected");
        Require(!await db.Set<OpenClawExecutionBinding>().AnyAsync(ct), "unexpected_execution_binding");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Add("X-Fixture-Control", settings.GetProperty("controlKey").GetString());
        var backend = await http.GetFromJsonAsync<JsonElement>("http://local-backend:9000/fixture/status", ct);
        Require(backend.GetProperty("completionCount").GetInt32() == 0 && backend.GetProperty("events").GetArrayLength() == 0,
            "unexpected_model_request");
        Require(sessions.Connections == 2 && sessions.Disposed == 2 && sessions.Starts == 0 && sessions.Waits == 0,
            "unexpected_execution_operation");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            verdict = "PASS",
            mode = "onboarding-only",
            version = "2026.11.3",
            protocol = 4,
            connectionId = connection.Id,
            profileRevision = profile.ProfileRevision,
            credentialVersion = reconnected.CredentialVersion,
            imported = true,
            reconnected = true,
            deviceTokenOnly = true,
            encrypted = true,
            unsupported = true,
            handshakes = sessions.Connections,
            agentCalls = sessions.Starts,
            waitCalls = sessions.Waits,
            modelRequests = 0,
            executionBindings = 0
        }));
        return 0;
    }
    private static void Require(bool value, string code) { if (!value) throw new OpenClawTransportException(code); }
    private sealed class Handshakes(IOpenClawSessionFactory actual) : IOpenClawSessionFactory
    {
        internal int Connections, Disposed, Starts, Waits;
        public async Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken ct)
        {
            Require(material.DeviceTokenOnly, "device_token_only_required");
            var session = await actual.ConnectAsync(connection, material, ct);
            Connections++;
            return new Session(this, session);
        }
        private sealed class Session(Handshakes owner, IOpenClawSession actualSession) : IOpenClawSession
        {
            public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken ct, OpenClawSystemInstructions? instructions = null)
            { owner.Starts++; throw new OpenClawTransportException("onboarding_start_forbidden"); }
            public Task<OpenClawObservation> WaitAsync(string run, string? turn, CancellationToken ct)
            { owner.Waits++; throw new OpenClawTransportException("onboarding_wait_forbidden"); }
            public async ValueTask DisposeAsync() { await actualSession.DisposeAsync(); owner.Disposed++; }
        }
    }
}
