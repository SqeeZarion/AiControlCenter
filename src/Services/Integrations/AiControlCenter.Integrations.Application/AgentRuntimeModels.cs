using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public sealed record AgentRuntimeCapabilities(
    bool Configured,
    bool VerifiedContract,
    bool SupportsStart,
    bool SupportsStatus,
    bool SupportsCancel,
    bool SupportsCallbacks,
    bool SupportsIdempotency,
    string ContractVersion,
    string SafeReason,
    bool SupportsPolling = false,
    bool SupportsAsyncResult = false,
    string VerificationSource = "",
    bool Experimental = false,
    bool ControlledExecutionEnabled = false);

public sealed record AgentRuntimeHealth(bool Healthy, string Code, string? SafeMessage, DateTimeOffset CheckedAt,
    int? ProfileRevision = null, int? CredentialVersion = null);
public sealed record AgentRuntimeCatalogDto(AgentRuntimeKind RuntimeType, string DisplayName,
    AgentRuntimeConnectionStatus Status, int ConfiguredConnections, int HealthyConnections,
    AgentRuntimeCapabilities Capabilities, DateTimeOffset? LastCheckedAt, string? SafeReason,
    OpenClawGatewayAvailability? GatewayAvailability = null);

public enum AgentRuntimeExecutionState { Submitted, Running, Succeeded, Failed, Cancelled, TimedOut, Ambiguous }
public enum AgentRuntimeDispatchEvidence { NotStarted, DispatchStarted, TransportAccepted, OutcomeUnknown }

public sealed record AgentRuntimeStartRequest(
    Guid OwnerUserId,
    Guid RunId,
    int StepSequence,
    string OperationId,
    string CorrelationId,
    string IdempotencyKey,
    string Input,
    string? SystemPrompt,
    DateTimeOffset DeadlineAt,
    string? CallbackUrl,
    string? CallbackToken,
    Guid? ExecutionId = null,
    Guid? CallbackCorrelationId = null,
    string? CallbackKeyReference = null,
    int? CallbackKeyVersion = null,
    string? SystemInstructionMode = null,
    string? ModelRoutesJson = null,
    string? ToolPolicyJson = null);

public sealed record AgentRuntimeStartResult(
    AgentRuntimeExecutionState State,
    AgentRuntimeDispatchEvidence DispatchEvidence,
    string? ExternalExecutionId,
    string? Output,
    string? SafeErrorCode,
    string? SafeError,
    DateTimeOffset? NextPollAt,
    bool AwaitingCallback = false);

public sealed record AgentRuntimeStatusResult(
    AgentRuntimeExecutionState State,
    string? Output,
    string? SafeErrorCode,
    string? SafeError,
    DateTimeOffset? NextPollAt);

public sealed record CreateAgentRuntimeConnectionCommand(
    AgentRuntimeKind RuntimeType,
    string DisplayName,
    string Endpoint,
    string? Secret,
    string ConfigurationJson);

public sealed record UpdateAgentRuntimeConnectionCommand(
    string DisplayName,
    string Endpoint,
    string? Secret,
    string ConfigurationJson,
    uint Version);

public sealed record AgentRuntimeConnectionDto(
    Guid Id,
    AgentRuntimeKind RuntimeType,
    string DisplayName,
    string Endpoint,
    string ConfigurationJson,
    string? SecretFingerprint,
    AgentRuntimeConnectionStatus Status,
    AgentRuntimeCapabilities Capabilities,
    DateTimeOffset? LastHealthCheckAt,
    string? LastSafeErrorCode,
    string? LastSafeError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    uint Version,
    OpenClawGatewayAvailability? GatewayAvailability = null);
