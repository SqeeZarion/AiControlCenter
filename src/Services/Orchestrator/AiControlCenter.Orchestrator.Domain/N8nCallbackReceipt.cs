namespace AiControlCenter.Orchestrator.Domain;

// Retained, append-only event evidence; no raw payload, signature or credentials.
public sealed class N8nCallbackReceipt
{
    private N8nCallbackReceipt() { }
    public Guid ExecutionId { get; private set; }
    public string EventId { get; private set; } = "";
    public string ContentHash { get; private set; } = "";
    public bool Applied { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }

    public static N8nCallbackReceipt Create(Guid execution, string eventId, string hash,
        bool applied, DateTimeOffset now) => new()
        { ExecutionId = execution, EventId = eventId, ContentHash = hash, Applied = applied, ReceivedAt = now };
}
