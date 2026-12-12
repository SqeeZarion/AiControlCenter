using AiControlCenter.Orchestrator.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence;

internal sealed class ExternalExecutionConfiguration : IEntityTypeConfiguration<ExternalExecution>
{
    public void Configure(EntityTypeBuilder<ExternalExecution> builder)
    {
        builder.ToTable("external_executions", table =>
        {
            table.HasCheckConstraint("ck_external_executions_step", "step_sequence > 0");
            table.HasCheckConstraint("ck_external_executions_poll", "poll_attempts >= 0 AND callback_sequence >= 0");
            table.HasCheckConstraint("ck_external_executions_deadline", "deadline_at > created_at");
            table.HasCheckConstraint("ck_external_executions_cancellation",
                "cancellation_confirmed_at IS NULL OR (cancellation_requested_at IS NOT NULL AND cancellation_confirmed_at >= cancellation_requested_at)");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.AgentRunId).HasColumnName("agent_run_id");
        builder.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
        builder.Property(x => x.RunStepId).HasColumnName("run_step_id");
        builder.Property(x => x.StepSequence).HasColumnName("step_sequence");
        builder.Property(x => x.RuntimeType).HasColumnName("runtime_type").HasMaxLength(ExternalExecution.RuntimeTypeMaxLength);
        builder.Property(x => x.RuntimeConnectionId).HasColumnName("runtime_connection_id");
        builder.Property(x => x.OperationId).HasColumnName("operation_id").HasMaxLength(ExternalExecution.OperationIdMaxLength);
        builder.Property(x => x.CorrelationId).HasColumnName("correlation_id").HasMaxLength(AgentRun.CorrelationIdMaxLength);
        builder.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(ExternalExecution.IdempotencyKeyMaxLength);
        builder.Property(x => x.ExternalExecutionId).HasColumnName("external_execution_id").HasMaxLength(ExternalExecution.ExternalIdMaxLength);
        builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.DispatchState).HasColumnName("dispatch_state").HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.Result).HasColumnName("result").HasMaxLength(ExternalExecution.ResultMaxLength);
        builder.Property(x => x.SafeErrorCode).HasColumnName("safe_error_code").HasMaxLength(128);
        builder.Property(x => x.SafeError).HasColumnName("safe_error").HasMaxLength(ExternalExecution.SafeErrorMaxLength);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        builder.Property(x => x.DeadlineAt).HasColumnName("deadline_at");
        builder.Property(x => x.SubmittedAt).HasColumnName("submitted_at");
        builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
        builder.Property(x => x.CancellationRequestedAt).HasColumnName("cancellation_requested_at");
        builder.Property(x => x.CancellationConfirmedAt).HasColumnName("cancellation_confirmed_at");
        builder.Property(x => x.NextPollAt).HasColumnName("next_poll_at");
        builder.Property(x => x.PollAttempts).HasColumnName("poll_attempts");
        builder.Property(x => x.CallbackSequence).HasColumnName("callback_sequence");
        builder.Property(x => x.LastCallbackHash).HasColumnName("last_callback_hash").HasMaxLength(128);
        builder.Property(x => x.CallbackContract).HasColumnName("callback_contract").HasMaxLength(64);
        builder.Property(x => x.CallbackCorrelationId).HasColumnName("callback_correlation_id");
        builder.Property(x => x.CallbackKeyReference).HasColumnName("callback_key_reference").HasMaxLength(128);
        builder.Property(x => x.CallbackKeyVersion).HasColumnName("callback_key_version");
        builder.HasIndex(x => x.CallbackCorrelationId).IsUnique();
        builder.Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        builder.HasOne<AgentRun>().WithMany().HasForeignKey(x => x.AgentRunId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RunStep>().WithMany().HasForeignKey(x => x.RunStepId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.OwnerUserId, x.IdempotencyKey }).IsUnique();
        builder.HasIndex(x => new { x.AgentRunId, x.StepSequence }).IsUnique();
    }
}
