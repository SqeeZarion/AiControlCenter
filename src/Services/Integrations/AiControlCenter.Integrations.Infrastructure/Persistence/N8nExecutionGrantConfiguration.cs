using AiControlCenter.Integrations.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AiControlCenter.Integrations.Infrastructure.Persistence;

internal sealed class N8nExecutionGrantConfiguration : IEntityTypeConfiguration<N8nExecutionGrant>
{
    public void Configure(EntityTypeBuilder<N8nExecutionGrant> builder)
    {
        builder.ToTable("n8n_execution_grants");
        builder.HasKey(x => new { x.OwnerUserId, x.RuntimeConnectionId });
        builder.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
        builder.Property(x => x.RuntimeConnectionId).HasColumnName("runtime_connection_id");
        builder.Property(x => x.ConfigurationHash).HasColumnName("configuration_hash").HasMaxLength(64);
        builder.Property(x => x.WorkflowHash).HasColumnName("workflow_hash").HasMaxLength(64);
        builder.Property(x => x.PublishedVersionId).HasColumnName("published_version_id").HasMaxLength(128);
        builder.Property(x => x.ApprovedAt).HasColumnName("approved_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.HasOne<AgentRuntimeConnection>().WithMany().HasForeignKey(x => x.RuntimeConnectionId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
