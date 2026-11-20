namespace AiControlCenter.Integrations.Domain;

// A durable no-redispatch tombstone. Never expire/reclaim this record automatically.
public sealed class N8nDispatchAdmission
{
    private N8nDispatchAdmission() { }
    public Guid OwnerUserId { get; private set; }
    public Guid RuntimeConnectionId { get; private set; }
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string RequestHash { get; private set; } = string.Empty;
    public Guid ClaimToken { get; private set; }
    public string Status { get; private set; } = "OutcomeUnknown";
    public string? ResultJson { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
}
