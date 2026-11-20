using AiControlCenter.Integrations.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AiControlCenter.Integrations.Infrastructure.Persistence;

internal sealed class N8nDispatchAdmissionConfiguration : IEntityTypeConfiguration<N8nDispatchAdmission>
{
    public void Configure(EntityTypeBuilder<N8nDispatchAdmission> builder)
    {
        builder.ToTable("n8n_dispatch_admissions", table => table.HasCheckConstraint(
            "ck_n8n_admission_status", "status IN ('OutcomeUnknown', 'Completed', 'Ambiguous')"));
        builder.HasKey(x => new { x.OwnerUserId, x.RuntimeConnectionId, x.IdempotencyKey });
        builder.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
        builder.Property(x => x.RuntimeConnectionId).HasColumnName("runtime_connection_id");
        builder.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(160);
        builder.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
        builder.Property(x => x.ClaimToken).HasColumnName("claim_token");
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(32);
        builder.Property(x => x.ResultJson).HasColumnName("result_json").HasColumnType("jsonb");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
        builder.HasOne<AgentRuntimeConnection>().WithMany().HasForeignKey(x => x.RuntimeConnectionId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
