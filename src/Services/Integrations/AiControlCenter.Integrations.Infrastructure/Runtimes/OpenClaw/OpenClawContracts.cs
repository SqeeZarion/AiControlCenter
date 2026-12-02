using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal sealed class OpenClawPairedMaterial
{
    public required string PrivateSeedBase64 { get; init; }
    public required string DeviceToken { get; init; }
    public bool DeviceTokenOnly { get; init; }
    public string[] Scopes { get; init; } = ["operator.read", "operator.write"];
    public override string ToString() => "[protected OpenClaw paired material]";
}

internal sealed record OpenClawTransportOptions
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int MaxMessageBytes { get; init; } = 262144;
    public int WaitMilliseconds { get; init; } = 1000;
    public void Validate()
    {
        if (new[] { ConnectTimeout, HandshakeTimeout, ReadTimeout }.Any(t => t <= TimeSpan.Zero || t > TimeSpan.FromMinutes(1))
            || MaxMessageBytes is < 1024 or > 1048576 || WaitMilliseconds is < 1 or > 5000)
            throw new OpenClawTransportException("openclaw_options_invalid");
    }
}

internal sealed class OpenClawTransportException(string code) : Exception("OpenClaw operation failed; inspect the safe code.")
{
    public string Code { get; } = code;
}
internal sealed record OpenClawAccepted(string RunId);
internal sealed record OpenClawObservation(AgentRuntimeStatusResult Result, string? TurnId);
internal interface IOpenClawSession : IAsyncDisposable
{
    Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest request, CancellationToken cancellationToken,
        OpenClawSystemInstructions? instructions = null);
    Task<OpenClawObservation> WaitAsync(string runId, string? expectedTurnId, CancellationToken cancellationToken);
}
internal interface IOpenClawSessionFactory
{
    Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection connection, OpenClawPairedMaterial material, CancellationToken cancellationToken);
}
