using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
#pragma warning disable CA1861

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddExternalExecutions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "runtime_connection_id",
            schema: "orchestrator",
            table: "agent_runs",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "runtime_type",
            schema: "orchestrator",
            table: "agent_runs",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "NativeOpenAI");

        migrationBuilder.CreateTable(
            name: "external_executions",
            schema: "orchestrator",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                agent_run_id = table.Column<Guid>(type: "uuid", nullable: false),
                owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                run_step_id = table.Column<Guid>(type: "uuid", nullable: false),
                step_sequence = table.Column<int>(type: "integer", nullable: false),
                runtime_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                runtime_connection_id = table.Column<Guid>(type: "uuid", nullable: true),
                operation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                external_execution_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                dispatch_state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                result = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                safe_error_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                safe_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                deadline_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                next_poll_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                poll_attempts = table.Column<int>(type: "integer", nullable: false),
                callback_sequence = table.Column<int>(type: "integer", nullable: false),
                last_callback_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_external_executions", x => x.id);
                table.CheckConstraint("ck_external_executions_deadline", "deadline_at > created_at");
                table.CheckConstraint("ck_external_executions_poll", "poll_attempts >= 0 AND callback_sequence >= 0");
                table.CheckConstraint("ck_external_executions_step", "step_sequence > 0");
                table.ForeignKey(
                    name: "FK_external_executions_agent_runs_agent_run_id",
                    column: x => x.agent_run_id,
                    principalSchema: "orchestrator",
                    principalTable: "agent_runs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_external_executions_run_steps_run_step_id",
                    column: x => x.run_step_id,
                    principalSchema: "orchestrator",
                    principalTable: "run_steps",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_external_executions_agent_run_id_step_sequence",
            schema: "orchestrator",
            table: "external_executions",
            columns: new[] { "agent_run_id", "step_sequence" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_external_executions_owner_user_id_idempotency_key",
            schema: "orchestrator",
            table: "external_executions",
            columns: new[] { "owner_user_id", "idempotency_key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_external_executions_run_step_id",
            schema: "orchestrator",
            table: "external_executions",
            column: "run_step_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "external_executions",
            schema: "orchestrator");

        migrationBuilder.DropColumn(
            name: "runtime_connection_id",
            schema: "orchestrator",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "runtime_type",
            schema: "orchestrator",
            table: "agent_runs");
    }
}
