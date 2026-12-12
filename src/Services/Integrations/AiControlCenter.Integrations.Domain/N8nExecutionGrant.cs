namespace AiControlCenter.Integrations.Domain;

// No row is created for legacy connections. An absent/revoked/mismatched grant is always denied.
public sealed class N8nExecutionGrant
{
    private N8nExecutionGrant() { }
    public Guid OwnerUserId { get; private set; }
    public Guid RuntimeConnectionId { get; private set; }
    public string ConfigurationHash { get; private set; } = string.Empty;
    public string WorkflowHash { get; private set; } = string.Empty;
    public string PublishedVersionId { get; private set; } = string.Empty;
    public DateTimeOffset ApprovedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public static N8nExecutionGrant Approve(Guid owner, Guid connection, string configurationHash,
        string workflowHash, string version, DateTimeOffset now) => new()
        {
            OwnerUserId = owner,
            RuntimeConnectionId = connection,
            ConfigurationHash = configurationHash,
            WorkflowHash = workflowHash,
            PublishedVersionId = version,
            ApprovedAt = now,
        };

    public void Revoke(DateTimeOffset now) => RevokedAt = now;
}
