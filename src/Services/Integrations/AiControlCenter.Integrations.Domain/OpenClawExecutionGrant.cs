namespace AiControlCenter.Integrations.Domain;

// Separate from runtime support, device-token revocation and execution history.
public sealed class OpenClawExecutionGrant
{
    private OpenClawExecutionGrant() { }
    public Guid OwnerUserId { get; private set; }
    public Guid RuntimeConnectionId { get; private set; }
    public int ProfileRevision { get; private set; }
    public int CredentialVersion { get; private set; }
    public string ConfigurationHash { get; private set; } = string.Empty;
    public DateTimeOffset ApprovedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public static OpenClawExecutionGrant Approve(Guid owner, Guid connection, int revision, int credentialVersion,
        string hash, DateTimeOffset now)
    {
        var grant = new OpenClawExecutionGrant { OwnerUserId = owner, RuntimeConnectionId = connection };
        grant.Renew(revision, credentialVersion, hash, now);
        return grant;
    }

    public void Renew(int revision, int credentialVersion, string hash, DateTimeOffset now)
    {
        if (RevokedAt is null && ProfileRevision == revision && CredentialVersion == credentialVersion && ConfigurationHash == hash)
            return;
        ProfileRevision = revision;
        CredentialVersion = credentialVersion;
        ConfigurationHash = hash;
        ApprovedAt = now;
        RevokedAt = null;
    }

    public void Revoke(DateTimeOffset now) => RevokedAt ??= now;
}
