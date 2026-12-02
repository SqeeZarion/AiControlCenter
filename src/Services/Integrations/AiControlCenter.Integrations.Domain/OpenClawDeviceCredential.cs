namespace AiControlCenter.Integrations.Domain;

// Only protected, already-paired material. No bootstrap credential is retained.
public sealed class OpenClawDeviceCredential
{
    public Guid OwnerUserId { get; set; }
    public Guid RuntimeConnectionId { get; set; }
    public int CredentialVersion { get; set; }
    public int? ProfileRevision { get; set; }
    public string EndpointHash { get; set; } = "";
    public string ProtectedMaterial { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
