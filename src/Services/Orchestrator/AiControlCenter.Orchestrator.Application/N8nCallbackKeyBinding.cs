namespace AiControlCenter.Orchestrator.Application;

public sealed record N8nCallbackKeyBinding(string Reference, int Version);
public sealed record N8nCallbackBinding(Guid ExecutionId, Guid OwnerUserId, Guid ConnectionId,
    string Contract, string KeyReference, int KeyVersion);
public sealed class N8nCallbackKeyUnavailableException : Exception;

// The resolver is server-owned. Neither payload IDs nor a mutable current version select a
// verification key. Only registration may resolve a connection's current version.
public interface IN8nCallbackKeyResolver
{
    Task<N8nCallbackKeyBinding> BindCurrentAsync(Guid ownerUserId, Guid connectionId, CancellationToken token);
}
