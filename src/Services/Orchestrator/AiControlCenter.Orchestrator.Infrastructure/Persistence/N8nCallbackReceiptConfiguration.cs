using AiControlCenter.Orchestrator.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence;

internal sealed class N8nCallbackReceiptConfiguration : IEntityTypeConfiguration<N8nCallbackReceipt>
{
    public void Configure(EntityTypeBuilder<N8nCallbackReceipt> builder)
    {
        builder.ToTable("n8n_callback_receipts");
        builder.HasKey(x => new { x.ExecutionId, x.EventId });
        builder.Property(x => x.ExecutionId).HasColumnName("execution_id");
        builder.Property(x => x.EventId).HasColumnName("event_id").HasMaxLength(128);
        builder.Property(x => x.ContentHash).HasColumnName("content_hash").HasMaxLength(64);
        builder.Property(x => x.Applied).HasColumnName("applied");
        builder.Property(x => x.ReceivedAt).HasColumnName("received_at");
        builder.HasOne<ExternalExecution>().WithMany().HasForeignKey(x => x.ExecutionId).OnDelete(DeleteBehavior.Restrict);
    }
}
