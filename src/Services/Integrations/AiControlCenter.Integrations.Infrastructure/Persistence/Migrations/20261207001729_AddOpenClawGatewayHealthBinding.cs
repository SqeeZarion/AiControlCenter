using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Integrations.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddOpenClawGatewayHealthBinding : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "gateway_health_credential_version",
            schema: "integrations",
            table: "agent_runtime_connections",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "gateway_health_profile_revision",
            schema: "integrations",
            table: "agent_runtime_connections",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "gateway_health_credential_version",
            schema: "integrations",
            table: "agent_runtime_connections");

        migrationBuilder.DropColumn(
            name: "gateway_health_profile_revision",
            schema: "integrations",
            table: "agent_runtime_connections");
    }
}
