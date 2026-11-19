using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
#pragma warning disable CA1861

namespace AiControlCenter.Integrations.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddAgentRuntimeConnections : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
                name: "agent_runtime_connections",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    runtime_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    endpoint = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    protected_secret = table.Column<string>(type: "character varying(16384)", maxLength: 16384, nullable: true),
                    secret_fingerprint = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    secret_version = table.Column<int>(type: "integer", nullable: false),
                    configuration_json = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    last_health_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_safe_error_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    last_safe_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_runtime_connections", x => x.id);
                });

        migrationBuilder.CreateIndex(
                name: "IX_agent_runtime_connections_owner_user_id_runtime_type_displa~",
                schema: "integrations",
                table: "agent_runtime_connections",
                columns: new[] { "owner_user_id", "runtime_type", "display_name" },
                unique: true);

        migrationBuilder.CreateIndex(
                name: "IX_agent_runtime_connections_owner_user_id_status",
                schema: "integrations",
                table: "agent_runtime_connections",
                columns: new[] { "owner_user_id", "status" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_runtime_connections",
            schema: "integrations");
    }
}
