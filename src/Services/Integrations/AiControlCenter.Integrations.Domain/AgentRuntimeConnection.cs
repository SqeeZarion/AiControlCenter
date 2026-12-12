namespace AiControlCenter.Integrations.Domain;

public enum AgentRuntimeKind { NativeOpenAI, Hermes, OpenClaw, N8n }
public enum AgentRuntimeConnectionStatus
{
    NotConfigured,
    Healthy,
    Degraded,
    Unavailable,
    Unsupported,
    Unknown,
    Revoked,
    Experimental,
}

public sealed class AgentRuntimeConnection
{
    public const int DisplayNameMaxLength = 100;
    public const int EndpointMaxLength = 2048;
    public const int ConfigurationMaxLength = 32_768;
    public const int SafeErrorMaxLength = 1000;
    private AgentRuntimeConnection() { }
    private AgentRuntimeConnection(Guid id, Guid ownerUserId, AgentRuntimeKind runtimeType,
        string displayName, string endpoint, string? protectedSecret, string? secretFingerprint,
        string configurationJson, DateTimeOffset now)
    {
        if (id == Guid.Empty || ownerUserId == Guid.Empty) throw new ArgumentException("Connection and owner are required.");
        if (!Enum.IsDefined(runtimeType) || runtimeType == AgentRuntimeKind.NativeOpenAI)
            throw new ArgumentOutOfRangeException(nameof(runtimeType));
        Id = id; OwnerUserId = ownerUserId; RuntimeType = runtimeType;
        DisplayName = Require(displayName, DisplayNameMaxLength, nameof(displayName));
        Endpoint = Require(endpoint, EndpointMaxLength, nameof(endpoint));
        ProtectedSecret = protectedSecret; SecretFingerprint = secretFingerprint;
        ConfigurationJson = Require(configurationJson, ConfigurationMaxLength, nameof(configurationJson));
        Status = AgentRuntimeConnectionStatus.NotConfigured;
        SecretVersion = 1; CreatedAt = UpdatedAt = now.ToUniversalTime();
    }

    public Guid Id { get; private set; }
    public Guid OwnerUserId { get; private set; }
    public AgentRuntimeKind RuntimeType { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public string Endpoint { get; private set; } = string.Empty;
    public string? ProtectedSecret { get; private set; }
    public string? SecretFingerprint { get; private set; }
    public int SecretVersion { get; private set; }
    public int ConfigurationRevision { get; private set; } = 1;
    public string ConfigurationJson { get; private set; } = "{}";
    public AgentRuntimeConnectionStatus Status { get; private set; }
    public DateTimeOffset? LastHealthCheckAt { get; private set; }
    public int? GatewayHealthProfileRevision { get; private set; }
    public int? GatewayHealthCredentialVersion { get; private set; }
    public string? LastSafeErrorCode { get; private set; }
    public string? LastSafeError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public uint Version { get; private set; }

    public static AgentRuntimeConnection Create(Guid id, Guid ownerUserId, AgentRuntimeKind runtimeType,
        string displayName, string endpoint, string? protectedSecret, string? secretFingerprint,
        string configurationJson, DateTimeOffset now) => new(id, ownerUserId, runtimeType, displayName,
            endpoint, protectedSecret, secretFingerprint, configurationJson, now);

    public void MarkHealth(AgentRuntimeConnectionStatus status, string? errorCode, string? safeError, DateTimeOffset now)
    {
        if (Status == AgentRuntimeConnectionStatus.Revoked) throw new InvalidOperationException("Connection is revoked.");
        if (status is AgentRuntimeConnectionStatus.Revoked or AgentRuntimeConnectionStatus.NotConfigured)
            throw new ArgumentOutOfRangeException(nameof(status));
        Status = status;
        LastSafeErrorCode = Optional(errorCode, 128, nameof(errorCode));
        LastSafeError = Optional(safeError, SafeErrorMaxLength, nameof(safeError));
        LastHealthCheckAt = UpdatedAt = now.ToUniversalTime();
    }

    public void Replace(string displayName, string endpoint, string configurationJson,
        string? protectedSecret, string? secretFingerprint, DateTimeOffset now)
    {
        if (Status == AgentRuntimeConnectionStatus.Revoked) throw new InvalidOperationException("Connection is revoked.");
        // Monotonic revision prevents changing A -> B -> A from resurrecting an old approval.
        if (!string.Equals(Endpoint, endpoint?.Trim(), StringComparison.Ordinal)
            || !string.Equals(ConfigurationJson, configurationJson?.Trim(), StringComparison.Ordinal)
            || protectedSecret is not null)
            ConfigurationRevision = checked(ConfigurationRevision + 1);
        DisplayName = Require(displayName, DisplayNameMaxLength, nameof(displayName));
        Endpoint = Require(endpoint, EndpointMaxLength, nameof(endpoint));
        ConfigurationJson = Require(configurationJson, ConfigurationMaxLength, nameof(configurationJson));
        if (protectedSecret is not null)
        {
            ProtectedSecret = protectedSecret;
            SecretFingerprint = secretFingerprint;
            SecretVersion++;
        }
        Status = AgentRuntimeConnectionStatus.NotConfigured;
        LastSafeErrorCode = LastSafeError = null;
        UpdatedAt = now.ToUniversalTime();
    }

    public void MarkGatewayHealth(bool available, string code, DateTimeOffset now, int? profileRevision, int? credentialVersion)
    {
        if (RuntimeType != AgentRuntimeKind.OpenClaw) throw new InvalidOperationException("OpenClaw Gateway health only.");
        MarkHealth(available ? AgentRuntimeConnectionStatus.Healthy : AgentRuntimeConnectionStatus.Degraded,
            code, null, now);
        GatewayHealthProfileRevision = profileRevision;
        GatewayHealthCredentialVersion = credentialVersion;
        if (profileRevision is null || credentialVersion is null) LastHealthCheckAt = null;
    }

    public void Revoke(DateTimeOffset now)
    {
        ProtectedSecret = null;
        Status = AgentRuntimeConnectionStatus.Revoked;
        RevokedAt = UpdatedAt = now.ToUniversalTime();
        LastSafeErrorCode = LastSafeError = null;
    }

    private static string Require(string? value, int max, string name)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) || normalized.Length > max
            ? throw new ArgumentException($"Value must contain 1-{max} characters.", name) : normalized;
    }
    private static string? Optional(string? value, int max, string name)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        return normalized.Length > max ? throw new ArgumentException($"Value exceeds {max} characters.", name) : normalized;
    }
}
