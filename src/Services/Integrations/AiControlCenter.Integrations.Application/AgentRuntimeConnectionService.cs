using System.Net;
using System.Text.Json;
using AiControlCenter.Integrations.Domain;

namespace AiControlCenter.Integrations.Application;

public sealed class AgentRuntimeConnectionService(
    IAgentRuntimeConnectionRepository connections,
    IEnumerable<IAgentRuntimeAdapter> adapters,
    IProviderCredentialProtector protector,
    IIntegrationsUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    AgentRuntimeEndpointPolicy endpointPolicy,
    IOpenClawGatewayHealth? gatewayHealth = null)
{
    public async Task<IReadOnlyCollection<AgentRuntimeConnectionDto>> ListAsync(Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        RequireOwner(ownerUserId);
        var items = await connections.ListAsync(ownerUserId, cancellationToken);
        var result = new List<AgentRuntimeConnectionDto>(items.Count);
        foreach (var item in items) result.Add(await ToDtoAsync(item, cancellationToken));
        return result;
    }

    public async Task<IReadOnlyCollection<AgentRuntimeCatalogDto>> GetCatalogAsync(Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        RequireOwner(ownerUserId);
        var items = await connections.ListAsync(ownerUserId, cancellationToken);
        var result = new List<AgentRuntimeCatalogDto>
        {
            new(AgentRuntimeKind.NativeOpenAI, "Native Worker", AgentRuntimeConnectionStatus.Healthy,
                1, 1, new(true, true, true, true, false, false, true,
                    "AiControlCenter native Worker v1", string.Empty,
                    SupportsPolling: true, SupportsAsyncResult: true,
                    VerificationSource: "AiControlCenter Stage 5 provider execution contract"),
                timeProvider.GetUtcNow(), null),
        };
        foreach (var runtime in new[] { AgentRuntimeKind.Hermes, AgentRuntimeKind.N8n, AgentRuntimeKind.OpenClaw })
        {
            var runtimeItems = items.Where(x => x.RuntimeType == runtime).ToArray();
            if (runtimeItems.Length == 0)
            {
                result.Add(new(runtime, runtime.ToString(), AgentRuntimeConnectionStatus.NotConfigured,
                    0, 0, UnconfiguredCapabilities(runtime), null, "Runtime connection is not configured."));
                continue;
            }
            var dtos = new List<AgentRuntimeConnectionDto>(runtimeItems.Length);
            foreach (var item in runtimeItems) dtos.Add(await ToDtoAsync(item, cancellationToken));
            var healthy = dtos.Count(x => x.Status == AgentRuntimeConnectionStatus.Healthy);
            var aggregateStatus = healthy > 0 ? AgentRuntimeConnectionStatus.Healthy
                : dtos.Any(x => x.Status == AgentRuntimeConnectionStatus.Degraded)
                    ? AgentRuntimeConnectionStatus.Degraded
                    : dtos[0].Status;
            var representative = dtos.OrderByDescending(x => x.Status == AgentRuntimeConnectionStatus.Healthy)
                .ThenByDescending(x => x.LastHealthCheckAt).First();
            result.Add(new(runtime, runtime.ToString(), aggregateStatus, runtimeItems.Length, healthy,
                representative.Capabilities, representative.LastHealthCheckAt,
                representative.LastSafeError ?? representative.Capabilities.SafeReason, representative.GatewayAvailability));
        }
        return result;
    }

    public async Task<AgentRuntimeConnectionDto> CreateAsync(Guid ownerUserId,
        CreateAgentRuntimeConnectionCommand command, CancellationToken cancellationToken)
    {
        RequireOwner(ownerUserId);
        RejectOpenClawGenericSecret(command.RuntimeType, command.Secret);
        ValidateConfiguration(command.ConfigurationJson);
        endpointPolicy.Validate(command.Endpoint);
        var id = Guid.NewGuid();
        var version = 1;
        var protectedSecret = string.IsNullOrWhiteSpace(command.Secret) ? null : protector.ProtectRuntimeSecret(
            command.Secret.Trim(), new(command.RuntimeType, ownerUserId, id, version));
        var fingerprint = string.IsNullOrWhiteSpace(command.Secret) ? null : protector.Fingerprint(command.Secret.Trim());
        var connection = AgentRuntimeConnection.Create(id, ownerUserId, command.RuntimeType,
            command.DisplayName, command.Endpoint, protectedSecret, fingerprint,
            command.ConfigurationJson, timeProvider.GetUtcNow());
        connections.Add(connection);
        await ValidateHealthAsync(connection, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(connection, cancellationToken);
    }

    public async Task<AgentRuntimeConnectionDto> UpdateAsync(Guid ownerUserId, Guid id,
        UpdateAgentRuntimeConnectionCommand command, CancellationToken cancellationToken)
    {
        RequireOwner(ownerUserId); ValidateConfiguration(command.ConfigurationJson); endpointPolicy.Validate(command.Endpoint);
        var connection = await RequireAsync(id, ownerUserId, true, cancellationToken);
        RejectOpenClawGenericSecret(connection.RuntimeType, command.Secret);
        if (connection.Version != command.Version) throw new InvalidOperationException("Runtime connection changed. Reload and retry.");
        string? protectedSecret = null; string? fingerprint = null;
        if (!string.IsNullOrWhiteSpace(command.Secret))
        {
            var nextVersion = connection.SecretVersion + 1;
            protectedSecret = protector.ProtectRuntimeSecret(command.Secret.Trim(),
                new(connection.RuntimeType, ownerUserId, connection.Id, nextVersion));
            fingerprint = protector.Fingerprint(command.Secret.Trim());
        }
        connection.Replace(command.DisplayName, command.Endpoint, command.ConfigurationJson,
            protectedSecret, fingerprint, timeProvider.GetUtcNow());
        await ValidateHealthAsync(connection, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(connection, cancellationToken);
    }

    public async Task<AgentRuntimeConnectionDto> ValidateAsync(Guid ownerUserId, Guid id,
        CancellationToken cancellationToken)
    {
        var connection = await RequireAsync(id, ownerUserId, true, cancellationToken);
        await ValidateHealthAsync(connection, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(connection, cancellationToken);
    }

    public async Task RevokeAsync(Guid ownerUserId, Guid id, CancellationToken cancellationToken)
    {
        var connection = await RequireAsync(id, ownerUserId, true, cancellationToken);
        connection.Revoke(timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    public async Task<(AgentRuntimeConnection Connection, IAgentRuntimeAdapter Adapter, string? Secret)> ResolveAsync(
        Guid ownerUserId, Guid connectionId, AgentRuntimeKind expectedRuntime, CancellationToken cancellationToken)
    {
        var connection = await RequireAsync(connectionId, ownerUserId, false, cancellationToken);
        try { endpointPolicy.Validate(connection.Endpoint); }
        catch (ArgumentException)
        {
            throw new InvalidOperationException(
                "Runtime endpoint no longer satisfies the deployment allowlist policy.");
        }
        if (connection.RuntimeType != expectedRuntime
            || expectedRuntime is not (AgentRuntimeKind.N8n or AgentRuntimeKind.Hermes or AgentRuntimeKind.OpenClaw)
                && connection.Status != AgentRuntimeConnectionStatus.Healthy)
            throw new InvalidOperationException("Runtime connection is not active for this owner and runtime.");
        var adapter = Adapter(expectedRuntime);
        var capabilities = await adapter.GetCapabilitiesAsync(connection, Unprotect(connection), cancellationToken);
        if (expectedRuntime == AgentRuntimeKind.OpenClaw && !capabilities.ControlledExecutionEnabled)
            throw new InvalidOperationException(capabilities.SafeReason);
        if (expectedRuntime == AgentRuntimeKind.Hermes && !capabilities.ControlledExecutionEnabled)
            throw new HermesExecutionControlException(capabilities.SafeReason);
        if (expectedRuntime == AgentRuntimeKind.N8n && !capabilities.ControlledExecutionEnabled)
            throw new N8nExecutionControlException(capabilities.SafeReason,
                "n8n controlled execution is disabled or requires configuration verification.");
        if (connection.Status != AgentRuntimeConnectionStatus.Healthy)
            throw new InvalidOperationException("Runtime connection is not active for this owner and runtime.");
        if (!capabilities.Configured || !ExecutionContractPermitted(connection, capabilities) || !capabilities.SupportsStart)
            throw new InvalidOperationException("Runtime adapter is not configured with a verified execution contract.");
        return (connection, adapter, Unprotect(connection));
    }

    // Only observation of an already accepted Hermes run bypasses NEW-dispatch approval.
    // Internal gRPC authentication, persisted owner/connection and endpoint policy remain mandatory.
    public async Task<(AgentRuntimeConnection Connection, IAgentRuntimeAdapter Adapter, string? Secret)> ResolveForObservationAsync(
        Guid ownerUserId, Guid connectionId, AgentRuntimeKind expectedRuntime, CancellationToken cancellationToken)
    {
        if (expectedRuntime != AgentRuntimeKind.Hermes)
            return await ResolveAsync(ownerUserId, connectionId, expectedRuntime, cancellationToken);
        var connection = await RequireAsync(connectionId, ownerUserId, false, cancellationToken);
        endpointPolicy.Validate(connection.Endpoint);
        if (connection.RuntimeType != expectedRuntime || connection.Status == AgentRuntimeConnectionStatus.Revoked)
            throw new InvalidOperationException("Runtime connection is not active for this owner and runtime.");
        return (connection, Adapter(expectedRuntime), Unprotect(connection));
    }

    private static bool ExecutionContractPermitted(AgentRuntimeConnection connection, AgentRuntimeCapabilities capabilities) =>
        capabilities.VerifiedContract || connection.RuntimeType is AgentRuntimeKind.Hermes or AgentRuntimeKind.OpenClaw && capabilities.ControlledExecutionEnabled;

    private async Task ValidateHealthAsync(AgentRuntimeConnection connection, CancellationToken cancellationToken)
    {
        try { endpointPolicy.Validate(connection.Endpoint); }
        catch (ArgumentException)
        {
            connection.MarkHealth(AgentRuntimeConnectionStatus.Unavailable,
                "runtime_endpoint_policy_rejected",
                "Runtime endpoint no longer satisfies the deployment allowlist policy.",
                timeProvider.GetUtcNow());
            return;
        }
        var adapter = Adapter(connection.RuntimeType);
        var secret = Unprotect(connection);
        if (connection.RuntimeType == AgentRuntimeKind.OpenClaw)
        {
            var probe = await adapter.GetHealthAsync(connection, secret, cancellationToken);
            connection.MarkGatewayHealth(probe.Healthy, probe.Code, probe.CheckedAt, probe.ProfileRevision, probe.CredentialVersion);
            return; // Gateway reachability is independent of the execution flag and Admin grant.
        }
        var capabilities = await adapter.GetCapabilitiesAsync(connection, secret, cancellationToken);
        if (capabilities.Experimental && !capabilities.ControlledExecutionEnabled)
        {
            var experimentalHealth = await adapter.GetHealthAsync(connection, secret, cancellationToken);
            connection.MarkHealth(experimentalHealth.Healthy ? AgentRuntimeConnectionStatus.Experimental
                : AgentRuntimeConnectionStatus.Degraded,
                experimentalHealth.Healthy ? "runtime_experimental" : experimentalHealth.Code,
                experimentalHealth.Healthy ? capabilities.SafeReason : experimentalHealth.SafeMessage,
                experimentalHealth.CheckedAt);
            return;
        }
        if (!capabilities.Configured || !ExecutionContractPermitted(connection, capabilities))
        {
            connection.MarkHealth(capabilities.Configured
                ? AgentRuntimeConnectionStatus.Unsupported : AgentRuntimeConnectionStatus.Unavailable,
                capabilities.Configured ? "runtime_contract_unverified" : "runtime_not_configured",
                capabilities.SafeReason, timeProvider.GetUtcNow());
            return;
        }
        var health = await adapter.GetHealthAsync(connection, secret, cancellationToken);
        connection.MarkHealth(health.Healthy ? AgentRuntimeConnectionStatus.Healthy : AgentRuntimeConnectionStatus.Degraded,
            health.Healthy ? null : health.Code, health.SafeMessage, health.CheckedAt);
    }

    private async Task<AgentRuntimeConnectionDto> ToDtoAsync(AgentRuntimeConnection connection,
        CancellationToken cancellationToken)
    {
        try { endpointPolicy.Validate(connection.Endpoint); }
        catch (ArgumentException)
        {
            var rejected = UnconfiguredCapabilities(connection.RuntimeType) with
            {
                Configured = false,
                VerifiedContract = false,
                SupportsStart = false,
                SupportsStatus = false,
                SupportsCancel = false,
                SafeReason = "Runtime endpoint no longer satisfies the deployment allowlist policy.",
            };
            return new(connection.Id, connection.RuntimeType, connection.DisplayName,
                connection.Endpoint, connection.ConfigurationJson, connection.SecretFingerprint,
                AgentRuntimeConnectionStatus.Unavailable, rejected,
                connection.LastHealthCheckAt, "runtime_endpoint_policy_rejected", rejected.SafeReason,
                connection.CreatedAt, connection.UpdatedAt, connection.Version);
        }
        var capabilities = await Adapter(connection.RuntimeType).GetCapabilitiesAsync(connection,
            Unprotect(connection), cancellationToken);
        var experimental = capabilities.Experimental && !capabilities.ControlledExecutionEnabled
            && connection.Status == AgentRuntimeConnectionStatus.Healthy;
        return new(connection.Id, connection.RuntimeType, connection.DisplayName,
            connection.Endpoint, connection.ConfigurationJson, connection.SecretFingerprint,
            experimental ? AgentRuntimeConnectionStatus.Experimental : connection.Status, capabilities,
            connection.LastHealthCheckAt, experimental ? "runtime_experimental" : connection.LastSafeErrorCode,
            experimental ? capabilities.SafeReason : connection.LastSafeError,
            connection.CreatedAt, connection.UpdatedAt, connection.Version,
            connection.RuntimeType == AgentRuntimeKind.OpenClaw
                ? gatewayHealth is null ? new("NotChecked", null, "openclaw_gateway_not_checked")
                    : await gatewayHealth.ReadAsync(connection, cancellationToken)
                : null);
    }

    private IAgentRuntimeAdapter Adapter(AgentRuntimeKind runtime) => adapters.SingleOrDefault(x => x.RuntimeType == runtime)
        ?? throw new InvalidOperationException($"Runtime adapter '{runtime}' is not registered.");
    private string? Unprotect(AgentRuntimeConnection connection) => connection.ProtectedSecret is null ? null
        : protector.UnprotectRuntimeSecret(connection.ProtectedSecret,
            new(connection.RuntimeType, connection.OwnerUserId, connection.Id, connection.SecretVersion));
    private async Task<AgentRuntimeConnection> RequireAsync(Guid id, Guid owner, bool tracking,
        CancellationToken token) => await connections.GetAsync(id, owner, tracking, token)
        ?? throw new KeyNotFoundException("Runtime connection was not found.");
    private static void RequireOwner(Guid owner) { if (owner == Guid.Empty) throw new ArgumentException("Owner is required."); }
    private static void RejectOpenClawGenericSecret(AgentRuntimeKind runtime, string? secret)
    {
        if (runtime == AgentRuntimeKind.OpenClaw && !string.IsNullOrWhiteSpace(secret))
            throw new OpenClawConnectionException("openclaw_requires_paired_device_import", 400);
    }
    private static void ValidateConfiguration(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > AgentRuntimeConnection.ConfigurationMaxLength)
            throw new ArgumentException("Runtime configuration is required and bounded.");
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            EnsureConfigurationContainsNoSecrets(document.RootElement);
        }
        catch (JsonException) { throw new ArgumentException("Runtime configuration must be a JSON object."); }
    }

    private static void EnsureConfigurationContainsNoSecrets(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var name = property.Name.Replace("_", string.Empty, StringComparison.Ordinal)
                    .Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
                if (name.Contains("secret", StringComparison.Ordinal)
                    || name.Contains("password", StringComparison.Ordinal)
                    || name.Contains("token", StringComparison.Ordinal)
                    || name.Contains("credential", StringComparison.Ordinal)
                    || name.Contains("apikey", StringComparison.Ordinal)
                    || name.Contains("authorization", StringComparison.Ordinal))
                    throw new ArgumentException(
                        "Runtime secrets must use the dedicated write-only secret field.");
                EnsureConfigurationContainsNoSecrets(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) EnsureConfigurationContainsNoSecrets(item);
        }
    }

    private static AgentRuntimeCapabilities UnconfiguredCapabilities(AgentRuntimeKind runtime) => runtime switch
    {
        AgentRuntimeKind.Hermes => new(false, false, true, true, true, false, true,
            "Hermes Runs API v1", "Configure an allowlisted Hermes endpoint.",
            SupportsPolling: true, SupportsAsyncResult: true,
            VerificationSource: "https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server",
            Experimental: true),
        AgentRuntimeKind.N8n => new(false, false, false, false, false, false, false,
            "AiControlCenter n8n synchronous webhook contract v1",
            "Experimental: upstream pre-execution deduplication is not guaranteed.",
            VerificationSource: "Pinned n8n 2.47.5 concurrency probe created two executions for one key",
            Experimental: true),
        AgentRuntimeKind.OpenClaw => new(false, false, false, false, false, false, false,
            "OpenClaw Gateway WebSocket protocol",
            "A versioned WebSocket transport is not enabled in this build.",
            VerificationSource: "https://docs.openclaw.ai/gateway/protocol"),
        _ => throw new ArgumentOutOfRangeException(nameof(runtime)),
    };
}

public sealed class AgentRuntimeEndpointPolicy
{
    private readonly HashSet<string> allowedHosts;

    public AgentRuntimeEndpointPolicy(IReadOnlySet<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        var validated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in allowedHosts)
        {
            var normalized = ValidateConfiguredHost(host);
            validated.Add(normalized);
        }
        this.allowedHosts = validated;
    }

    public void Validate(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query))
            throw new ArgumentException(
                "Runtime endpoint must be an absolute HTTP(S) URL without user info, query or fragment.");
        if (!allowedHosts.Contains(uri.Host))
            throw new ArgumentException("Runtime endpoint host is not allowlisted.");
    }

    private static string ValidateConfiguredHost(string? host)
    {
        var normalized = host?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)
            || !string.Equals(normalized, host, StringComparison.Ordinal)
            || normalized.EndsWith('.')
            || string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(normalized, out _)
            || normalized.Any(character => character > 127)
            || normalized.Split('.').Any(label => label.Length is 0 or > 63
                || label.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith('-')
                || label.EndsWith('-')
                || label.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')))
            throw new ArgumentException("Runtime allowlisted host must be a trusted DNS name.", nameof(host));
        return normalized;
    }
}
