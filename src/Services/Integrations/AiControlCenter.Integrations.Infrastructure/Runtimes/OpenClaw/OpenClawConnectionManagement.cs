using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal sealed record OpenClawOnboardingOptions
{
    public TimeSpan VerificationTimeout { get; init; } = TimeSpan.FromSeconds(20);
}

// Profile/onboarding only. Never resolves an execution adapter or calls Start/Wait.
internal sealed class OpenClawConnectionManagement(IServiceScopeFactory scopes, AgentRuntimeEndpointPolicy policy,
    IProviderCredentialProtector protector, OpenClawCredentialStore credentials, IOpenClawSessionFactory sessions,
    TimeProvider clock, OpenClawOnboardingOptions options) : OpenClawDatabase(scopes), IOpenClawConnectionManagement
{
    public Task<OpenClawProfileDto> GetAsync(Guid owner, Guid connection, CancellationToken token) =>
        Safe(async () => Dto(await Snapshot(owner, connection, token)), token);

    public Task<OpenClawProfileDto> SetProfileAsync(Guid owner, Guid connection, SetOpenClawProfileCommand command, CancellationToken token) =>
        Safe(() => Database(async (db, ct) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
            var current = await Lock(db, owner, connection, ct);
            if (current.Version != command.Version) throw new OpenClawConnectionException("openclaw_profile_changed");
            if (command.Configuration is null) throw new OpenClawConnectionException("openclaw_profile_invalid", 400);
            command.Configuration.Validate();
            ValidateEndpoint(command.Endpoint);
            // jsonb reorders keys/whitespace on read. Compare the typed profile, not serialized JSON text.
            var sameProfile = false;
            try
            {
                sameProfile = current.Endpoint == command.Endpoint.Trim()
                    && OpenClawProfileConfiguration.Parse(current.ConfigurationJson) == command.Configuration;
            }
            catch (OpenClawConnectionException) { } // An unconfigured/legacy profile must be explicitly replaced.
            if (!sameProfile)
                current.Replace(current.DisplayName, command.Endpoint, command.Configuration.ToJson(), null, null, clock.GetUtcNow());
            current.MarkHealth(AgentRuntimeConnectionStatus.Unsupported, "openclaw_dispatch_disabled",
                "Profile configured; execution remains unsupported.", clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            var latest = await Latest(db, owner, connection, ct);
            await transaction.CommitAsync(ct);
            return Dto(new(current, latest));
        }, token), token);

    public Task<OpenClawProfileDto> ImportAsync(Guid owner, Guid connection, ImportOpenClawDeviceCommand command, CancellationToken token) =>
        Safe(async () =>
        {
            using var deadline = Deadline(token);
            var snapshot = await Snapshot(owner, connection, deadline.Token);
            Validate(snapshot.Connection);
            if (command.ProfileRevision != snapshot.Connection.ConfigurationRevision)
                throw new OpenClawConnectionException("openclaw_profile_changed");
            var material = new OpenClawPairedMaterial
            { PrivateSeedBase64 = command.PrivateSeedBase64, DeviceToken = command.DeviceToken, DeviceTokenOnly = true };
            if (string.IsNullOrWhiteSpace(material.PrivateSeedBase64) || material.PrivateSeedBase64.Length > 128)
                throw new OpenClawConnectionException("openclaw_credentials_invalid", 400);
            OpenClawCredentialStore.ValidateMaterial(material);
            await using (await sessions.ConnectAsync(snapshot.Connection, material, deadline.Token)) { }
            deadline.Token.ThrowIfCancellationRequested();
            return await Database(async (db, ct) =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
                var current = await Lock(db, owner, connection, ct);
                var latest = await Latest(db, owner, connection, ct);
                RequireUnchanged(snapshot, current, latest);
                var version = checked((latest?.CredentialVersion ?? 0) + 1);
                var saved = new OpenClawDeviceCredential
                {
                    OwnerUserId = owner,
                    RuntimeConnectionId = connection,
                    CredentialVersion = version,
                    ProfileRevision = current.ConfigurationRevision,
                    EndpointHash = OpenClawEndpoint.ConfigurationHash(current),
                    ProtectedMaterial = protector.ProtectRuntimeSecret(JsonSerializer.Serialize(material),
                        new(AgentRuntimeKind.OpenClaw, owner, connection, version, current.ConfigurationRevision)),
                    CreatedAt = clock.GetUtcNow(),
                };
                db.Add(saved);
                await db.SaveChangesAsync(ct);
                await db.Entry(saved).ReloadAsync(ct);
                await transaction.CommitAsync(ct);
                return Dto(new(current, saved));
            }, deadline.Token);
        }, token);

    public Task<OpenClawProfileDto> VerifyStoredAsync(Guid owner, Guid connection, CancellationToken token) =>
        Safe(async () =>
        {
            using var deadline = Deadline(token);
            var snapshot = await Snapshot(owner, connection, deadline.Token);
            Validate(snapshot.Connection);
            if (snapshot.Credential?.ProfileRevision != snapshot.Connection.ConfigurationRevision)
                throw new OpenClawConnectionException("openclaw_credentials_require_import");
            var loaded = await credentials.LoadAsync(owner, connection, snapshot.Credential.CredentialVersion,
                OpenClawEndpoint.ConfigurationHash(snapshot.Connection), deadline.Token);
            if (!loaded.Material.DeviceTokenOnly) throw new OpenClawConnectionException("openclaw_credentials_require_import");
            await using (await sessions.ConnectAsync(loaded.Connection, loaded.Material, deadline.Token)) { }
            var current = await Snapshot(owner, connection, deadline.Token);
            RequireUnchanged(snapshot, current.Connection, current.Credential);
            return Dto(current);
        }, token);

    private CancellationTokenSource Deadline(CancellationToken caller)
    {
        if (options.VerificationTimeout <= TimeSpan.Zero || options.VerificationTimeout > TimeSpan.FromSeconds(20))
            throw new OpenClawConnectionException("openclaw_verification_configuration_invalid", 503);
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(options.VerificationTimeout);
        return deadline;
    }
    private Task<SnapshotData> Snapshot(Guid owner, Guid connection, CancellationToken token) => Database(async (db, ct) =>
        new SnapshotData(await Connection(db, owner, connection, ct) ?? throw new KeyNotFoundException("Runtime connection was not found."),
            await Latest(db, owner, connection, ct)), token);
    private static Task<OpenClawDeviceCredential?> Latest(IntegrationsDbContext db, Guid owner, Guid connection, CancellationToken ct) =>
        db.Set<OpenClawDeviceCredential>().AsNoTracking().Where(x => x.OwnerUserId == owner && x.RuntimeConnectionId == connection)
            .OrderByDescending(x => x.CredentialVersion).FirstOrDefaultAsync(ct);
    private static async Task<AgentRuntimeConnection> Lock(IntegrationsDbContext db, Guid owner, Guid connection, CancellationToken ct) =>
        await db.AgentRuntimeConnections.FromSqlInterpolated($"""
            SELECT *, xmin FROM integrations.agent_runtime_connections WHERE id={connection} AND owner_user_id={owner}
            AND runtime_type='OpenClaw' AND status <> 'Revoked' FOR NO KEY UPDATE
            """).SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Runtime connection was not found.");
    private void ValidateEndpoint(string endpoint)
    {
        try
        {
            policy.Validate(endpoint);
            if (new Uri(endpoint).Scheme != "https") throw new ArgumentException("HTTPS is required.", nameof(endpoint));
        }
        catch (ArgumentException) { throw new OpenClawConnectionException("openclaw_endpoint_rejected", 400); }
    }
    private void Validate(AgentRuntimeConnection connection)
    {
        ValidateEndpoint(connection.Endpoint);
        OpenClawProfileConfiguration.Parse(connection.ConfigurationJson);
    }
    private OpenClawProfileDto Dto(SnapshotData snapshot)
    {
        Validate(snapshot.Connection);
        var c = snapshot.Connection;
        var credential = snapshot.Credential;
        var matches = credential is not null && credential.RevokedAt is null
            && credential.ProfileRevision == c.ConfigurationRevision && credential.EndpointHash == OpenClawEndpoint.ConfigurationHash(c);
        return new(c.Id, c.Endpoint, c.ConfigurationRevision, c.Version, OpenClawProfileConfiguration.Parse(c.ConfigurationJson),
            credential?.CredentialVersion, matches, credential?.CreatedAt);
    }
    private static void RequireUnchanged(SnapshotData original, AgentRuntimeConnection current, OpenClawDeviceCredential? latest)
    {
        if (current.ConfigurationRevision != original.Connection.ConfigurationRevision
            || OpenClawEndpoint.ConfigurationHash(current) != OpenClawEndpoint.ConfigurationHash(original.Connection))
            throw new OpenClawConnectionException("openclaw_profile_changed");
        if (latest?.CredentialVersion != original.Credential?.CredentialVersion || latest?.RevokedAt != original.Credential?.RevokedAt)
            throw new OpenClawConnectionException("openclaw_credentials_changed");
    }
    private static async Task<T> Safe<T>(Func<Task<T>> action, CancellationToken caller)
    {
        try { return await action(); }
        catch (OpenClawTransportException error)
        {
            var code = error.Code == "openclaw_rpc_rejected" ? "openclaw_device_auth_rejected" : error.Code;
            var status = code is "openclaw_device_auth_rejected" or "openclaw_handshake_rejected" ? 401
                : code.Contains("timeout", StringComparison.Ordinal) ? 504 : code == "openclaw_credentials_invalid" ? 400 : 503;
            throw new OpenClawConnectionException(code, status);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new OpenClawConnectionException("openclaw_verification_timeout", 504); }
    }
    private sealed record SnapshotData(AgentRuntimeConnection Connection, OpenClawDeviceCredential? Credential);
}
