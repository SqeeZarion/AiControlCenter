using AiControlCenter.Integrations.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AiControlCenter.Integrations.Infrastructure.Persistence;

internal sealed class OpenClawDeviceCredentialConfiguration : IEntityTypeConfiguration<OpenClawDeviceCredential>
{
    public void Configure(EntityTypeBuilder<OpenClawDeviceCredential> b)
    {
        b.ToTable("openclaw_device_credentials");
        b.HasKey(x => new { x.OwnerUserId, x.RuntimeConnectionId, x.CredentialVersion });
        b.Property(x => x.EndpointHash).HasMaxLength(64);
        b.HasOne<AgentRuntimeConnection>().WithMany().HasForeignKey(x => x.RuntimeConnectionId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class OpenClawExecutionBindingConfiguration : IEntityTypeConfiguration<OpenClawExecutionBinding>
{
    public void Configure(EntityTypeBuilder<OpenClawExecutionBinding> b)
    {
        b.ToTable("openclaw_execution_bindings");
        b.HasKey(x => new { x.OwnerUserId, x.RuntimeConnectionId, x.ExecutionId });
        b.Property(x => x.IdempotencyKey).HasMaxLength(160);
        b.Property(x => x.RequestHash).HasMaxLength(64);
        b.Property(x => x.EndpointHash).HasMaxLength(64);
        b.Property(x => x.Status).HasMaxLength(32);
        b.Property(x => x.UpstreamRunId).HasMaxLength(256);
        b.Property(x => x.ReceiptTurnId).HasMaxLength(256);
        b.Property(x => x.ResultJson).HasColumnType("jsonb");
        b.HasIndex(x => new { x.OwnerUserId, x.RuntimeConnectionId, x.IdempotencyKey }).IsUnique();
        b.HasIndex(x => new { x.OwnerUserId, x.RuntimeConnectionId, x.UpstreamRunId }).IsUnique();
        b.HasOne<AgentRuntimeConnection>().WithMany().HasForeignKey(x => x.RuntimeConnectionId).OnDelete(DeleteBehavior.Restrict);
    }
}
