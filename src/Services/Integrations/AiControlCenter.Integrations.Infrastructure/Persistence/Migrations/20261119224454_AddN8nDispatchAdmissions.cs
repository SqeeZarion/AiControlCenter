using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Integrations.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddN8nDispatchAdmissions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "n8n_dispatch_admissions",
            schema: "integrations",
            columns: table => new
            {
                owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                runtime_connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                request_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                claim_token = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                result_json = table.Column<string>(type: "jsonb", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_n8n_dispatch_admissions", x => new { x.owner_user_id, x.runtime_connection_id, x.idempotency_key });
                table.CheckConstraint("ck_n8n_admission_status", "status IN ('OutcomeUnknown', 'Completed', 'Ambiguous')");
                table.ForeignKey(
                    name: "FK_n8n_dispatch_admissions_agent_runtime_connections_runtime_c~",
                    column: x => x.runtime_connection_id,
                    principalSchema: "integrations",
                    principalTable: "agent_runtime_connections",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_n8n_dispatch_admissions_runtime_connection_id",
            schema: "integrations",
            table: "n8n_dispatch_admissions",
            column: "runtime_connection_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "n8n_dispatch_admissions",
            schema: "integrations");
    }
}
