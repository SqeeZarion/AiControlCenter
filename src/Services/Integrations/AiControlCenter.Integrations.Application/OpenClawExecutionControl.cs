namespace AiControlCenter.Integrations.Application;

// Administrative consent only, never an execution capability or remote policy attestation.
public sealed record OpenClawExecutionAccess(bool Approved, string Code,
    int? ApprovedProfileRevision = null, int? ApprovedCredentialVersion = null,
    DateTimeOffset? ApprovedAt = null, DateTimeOffset? RevokedAt = null);

public interface IOpenClawExecutionControl
{
    Task<OpenClawExecutionAccess> GetAsync(Guid owner, Guid connection, CancellationToken token);
    Task<OpenClawExecutionAccess> SetAsync(Guid owner, Guid connection, bool enabled, CancellationToken token);
}
