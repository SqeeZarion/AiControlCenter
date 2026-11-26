using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddN8nAsyncCallbacks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "callback_contract",
            schema: "orchestrator",
            table: "external_executions",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "callback_correlation_id",
            schema: "orchestrator",
            table: "external_executions",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "n8n_callback_receipts",
            schema: "orchestrator",
            columns: table => new
            {
                execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                event_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                applied = table.Column<bool>(type: "boolean", nullable: false),
                received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_n8n_callback_receipts", x => new { x.execution_id, x.event_id });
                table.ForeignKey(
                    name: "FK_n8n_callback_receipts_external_executions_execution_id",
                    column: x => x.execution_id,
                    principalSchema: "orchestrator",
                    principalTable: "external_executions",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.AddColumn<string>(name: "callback_key_reference", schema: "orchestrator",
            table: "external_executions", type: "character varying(128)", maxLength: 128, nullable: true);
        migrationBuilder.AddColumn<int>(name: "callback_key_version", schema: "orchestrator",
            table: "external_executions", type: "integer", nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_external_executions_callback_correlation_id",
            schema: "orchestrator",
            table: "external_executions",
            column: "callback_correlation_id",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "callback_key_reference", schema: "orchestrator", table: "external_executions");
        migrationBuilder.DropColumn(name: "callback_key_version", schema: "orchestrator", table: "external_executions");
        migrationBuilder.DropTable(
            name: "n8n_callback_receipts",
            schema: "orchestrator");

        migrationBuilder.DropIndex(
            name: "IX_external_executions_callback_correlation_id",
            schema: "orchestrator",
            table: "external_executions");

        migrationBuilder.DropColumn(
            name: "callback_contract",
            schema: "orchestrator",
            table: "external_executions");

        migrationBuilder.DropColumn(
            name: "callback_correlation_id",
            schema: "orchestrator",
            table: "external_executions");
    }
}
