using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Integrations.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddN8nExecutionGrants : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "configuration_revision", schema: "integrations", table: "agent_runtime_connections",
            type: "integer", nullable: false, defaultValue: 1);
        migrationBuilder.CreateTable(
            name: "n8n_execution_grants",
            schema: "integrations",
            columns: table => new
            {
                owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                runtime_connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                configuration_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                workflow_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                published_version_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_n8n_execution_grants", x => new { x.owner_user_id, x.runtime_connection_id });
                table.ForeignKey(
                    name: "FK_n8n_execution_grants_agent_runtime_connections_runtime_conn~",
                    column: x => x.runtime_connection_id,
                    principalSchema: "integrations",
                    principalTable: "agent_runtime_connections",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_n8n_execution_grants_runtime_connection_id",
            schema: "integrations",
            table: "n8n_execution_grants",
            column: "runtime_connection_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "n8n_execution_grants",
            schema: "integrations");
        migrationBuilder.DropColumn(name: "configuration_revision", schema: "integrations", table: "agent_runtime_connections");
    }
}
