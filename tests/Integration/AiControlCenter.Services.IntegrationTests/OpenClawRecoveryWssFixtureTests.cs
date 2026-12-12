using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class OpenClawRecoveryWssFixtureTests
{
    [Theory]
    [InlineData("token")]
    [InlineData("bootstrap-token")]
    public async Task DeviceOnlyHandshakeRejectsOtherAuthMethodsBeforeAnyAgent(string authMethod)
    {
        await using var fixture = new OpenClawRecoveryWssFixture { AuthMethodOverride = authMethod };
        await fixture.StartAsync();
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw,
            "synthetic import", fixture.Endpoint, null, null, fixture.Configuration, DateTimeOffset.UtcNow);
        var material = new OpenClawPairedMaterial { PrivateSeedBase64 = fixture.Material.PrivateSeedBase64,
            DeviceToken = fixture.Material.DeviceToken, DeviceTokenOnly = true };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<OpenClawTransportException>(() => fixture.ClientFactory(
            new(new HashSet<string> { OpenClawRecoveryWssFixture.DnsName })).ConnectAsync(connection, material, deadline.Token));
        Assert.Equal("openclaw_handshake_rejected", error.Code);
        Assert.Equal(0, fixture.Agents);
        Assert.Equal(0, fixture.Waits);
    }
    [Fact]
    public async Task FixtureAcceptsProductionSignedSessionOverPinnedTls()
    {
        await using var fixture = new OpenClawRecoveryWssFixture();
        await fixture.StartAsync();
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw,
            "synthetic fixture self-check", fixture.Endpoint, null, null, fixture.Configuration, DateTimeOffset.UtcNow);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await using var socket = await fixture.ClientFactory(new(new HashSet<string> { OpenClawRecoveryWssFixture.DnsName }))
                .ConnectAsync(connection, fixture.Material, deadline.Token);
            var accepted = await socket.StartAsync(new AgentRuntimeStartRequest(connection.OwnerUserId, Guid.NewGuid(), 1,
                "fixture-self-check", "fixture-self-check", "fixture-self-check", "synthetic input", null,
                DateTimeOffset.UtcNow.AddMinutes(1), null, null, Guid.NewGuid()), deadline.Token);
            Assert.Equal(fixture.UpstreamId, accepted.RunId);
            Assert.Equal(1, fixture.Agents);
        }
        catch
        {
            var serverCategory = fixture.ProtocolFailure.Task.IsCompletedSuccessfully
                ? (await fixture.ProtocolFailure.Task).GetType().Name : "none";
            throw new InvalidOperationException("WSS fixture self-check: " + fixture.ClientFailureCategory
                + "; connections=" + fixture.Connections + "; server category="
                + serverCategory
                + "; raw details suppressed.");
        }
    }
}
