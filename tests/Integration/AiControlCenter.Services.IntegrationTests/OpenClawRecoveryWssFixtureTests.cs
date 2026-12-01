using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class OpenClawRecoveryWssFixtureTests
{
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
