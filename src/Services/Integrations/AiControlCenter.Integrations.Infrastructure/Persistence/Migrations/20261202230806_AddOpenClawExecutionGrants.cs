using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Integrations.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddOpenClawExecutionGrants : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "openclaw_execution_grants",
            schema: "integrations",
            columns: table => new
            {
                owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                runtime_connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                profile_revision = table.Column<int>(type: "integer", nullable: false),
                credential_version = table.Column<int>(type: "integer", nullable: false),
                configuration_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_openclaw_execution_grants", x => new { x.owner_user_id, x.runtime_connection_id });
                table.ForeignKey(
                    name: "FK_openclaw_execution_grants_agent_runtime_connections_runtime~",
                    column: x => x.runtime_connection_id,
                    principalSchema: "integrations",
                    principalTable: "agent_runtime_connections",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_openclaw_execution_grants_runtime_connection_id",
            schema: "integrations",
            table: "openclaw_execution_grants",
            column: "runtime_connection_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "openclaw_execution_grants",
            schema: "integrations");
    }
}
