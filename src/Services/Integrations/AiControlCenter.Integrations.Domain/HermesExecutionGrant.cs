namespace AiControlCenter.Integrations.Domain;

// Permission is not a claim that Hermes is a verified/production-ready runtime.
public sealed class HermesExecutionGrant
{
    private HermesExecutionGrant() { }
    public Guid OwnerUserId { get; private set; }
    public Guid RuntimeConnectionId { get; private set; }
    public string ConfigurationHash { get; private set; } = string.Empty;
    public DateTimeOffset ApprovedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public static HermesExecutionGrant Approve(Guid owner, Guid connection, string hash, DateTimeOffset now) => new()
    {
        OwnerUserId = owner,
        RuntimeConnectionId = connection,
        ConfigurationHash = hash,
        ApprovedAt = now,
    };

    public void Revoke(DateTimeOffset now) => RevokedAt = now;
}
