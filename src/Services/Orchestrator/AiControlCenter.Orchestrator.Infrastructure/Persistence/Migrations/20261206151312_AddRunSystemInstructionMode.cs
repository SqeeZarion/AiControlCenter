using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddRunSystemInstructionMode : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "system_instruction_mode",
            schema: "orchestrator",
            table: "agent_runs",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "system_instruction_mode",
            schema: "orchestrator",
            table: "agent_runs");
    }
}
