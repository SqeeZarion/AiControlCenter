using AiControlCenter.Integrations.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AiControlCenter.Integrations.Infrastructure.Persistence;

internal sealed class AgentRuntimeConnectionConfiguration : IEntityTypeConfiguration<AgentRuntimeConnection>
{
    public void Configure(EntityTypeBuilder<AgentRuntimeConnection> builder)
    {
        builder.ToTable("agent_runtime_connections");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
        builder.Property(x => x.RuntimeType).HasColumnName("runtime_type").HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(AgentRuntimeConnection.DisplayNameMaxLength);
        builder.Property(x => x.Endpoint).HasColumnName("endpoint").HasMaxLength(AgentRuntimeConnection.EndpointMaxLength);
        builder.Property(x => x.ProtectedSecret).HasColumnName("protected_secret").HasMaxLength(16_384);
        builder.Property(x => x.SecretFingerprint).HasColumnName("secret_fingerprint").HasMaxLength(80);
        builder.Property(x => x.SecretVersion).HasColumnName("secret_version");
        builder.Property(x => x.ConfigurationRevision).HasColumnName("configuration_revision").HasDefaultValue(1);
        builder.Property(x => x.ConfigurationJson).HasColumnName("configuration_json").HasColumnType("jsonb");
        builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.LastHealthCheckAt).HasColumnName("last_health_check_at");
        builder.Property(x => x.GatewayHealthProfileRevision).HasColumnName("gateway_health_profile_revision");
        builder.Property(x => x.GatewayHealthCredentialVersion).HasColumnName("gateway_health_credential_version");
        builder.Property(x => x.LastSafeErrorCode).HasColumnName("last_safe_error_code").HasMaxLength(128);
        builder.Property(x => x.LastSafeError).HasColumnName("last_safe_error").HasMaxLength(AgentRuntimeConnection.SafeErrorMaxLength);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        builder.HasIndex(x => new { x.OwnerUserId, x.RuntimeType, x.DisplayName }).IsUnique();
        builder.HasIndex(x => new { x.OwnerUserId, x.Status });
    }
}

internal sealed class AgentRuntimeConnectionRepository(IntegrationsDbContext dbContext)
    : Application.IAgentRuntimeConnectionRepository
{
    public async Task<IReadOnlyCollection<AgentRuntimeConnection>> ListAsync(Guid ownerUserId,
        CancellationToken cancellationToken) => await dbContext.AgentRuntimeConnections.AsNoTracking()
        .Where(x => x.OwnerUserId == ownerUserId).OrderBy(x => x.DisplayName).ToArrayAsync(cancellationToken);

    public Task<AgentRuntimeConnection?> GetAsync(Guid id, Guid ownerUserId, bool tracking,
        CancellationToken cancellationToken)
    {
        var query = dbContext.AgentRuntimeConnections.AsQueryable();
        if (!tracking) query = query.AsNoTracking();
        return query.SingleOrDefaultAsync(x => x.Id == id && x.OwnerUserId == ownerUserId, cancellationToken);
    }

    public void Add(AgentRuntimeConnection connection) => dbContext.AgentRuntimeConnections.Add(connection);
}
