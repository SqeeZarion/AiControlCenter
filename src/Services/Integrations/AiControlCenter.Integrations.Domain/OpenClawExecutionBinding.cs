namespace AiControlCenter.Integrations.Domain;

// OutcomeUnknown is a durable no-redispatch tombstone, committed before agent can be sent.
public sealed class OpenClawExecutionBinding
{
    public Guid OwnerUserId { get; set; }
    public Guid RuntimeConnectionId { get; set; }
    public Guid ExecutionId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string EndpointHash { get; set; } = "";
    public int CredentialVersion { get; set; }
    public Guid ClaimToken { get; set; }
    public string Status { get; set; } = "OutcomeUnknown";
    public string? UpstreamRunId { get; set; }
    public string? ReceiptTurnId { get; set; }
    public string? ResultJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
