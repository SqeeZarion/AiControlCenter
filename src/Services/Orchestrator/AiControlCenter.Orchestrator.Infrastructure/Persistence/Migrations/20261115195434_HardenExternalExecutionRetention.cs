using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class HardenExternalExecutionRetention : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
                name: "FK_external_executions_agent_runs_agent_run_id",
                schema: "orchestrator",
                table: "external_executions");

        migrationBuilder.DropForeignKey(
                name: "FK_external_executions_run_steps_run_step_id",
                schema: "orchestrator",
                table: "external_executions");

        migrationBuilder.AddForeignKey(
                name: "FK_external_executions_agent_runs_agent_run_id",
                schema: "orchestrator",
                table: "external_executions",
                column: "agent_run_id",
                principalSchema: "orchestrator",
                principalTable: "agent_runs",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
                name: "FK_external_executions_run_steps_run_step_id",
                schema: "orchestrator",
                table: "external_executions",
                column: "run_step_id",
                principalSchema: "orchestrator",
                principalTable: "run_steps",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
                name: "FK_external_executions_agent_runs_agent_run_id",
                schema: "orchestrator",
                table: "external_executions");

        migrationBuilder.DropForeignKey(
                name: "FK_external_executions_run_steps_run_step_id",
                schema: "orchestrator",
                table: "external_executions");

        migrationBuilder.AddForeignKey(
                name: "FK_external_executions_agent_runs_agent_run_id",
                schema: "orchestrator",
                table: "external_executions",
                column: "agent_run_id",
                principalSchema: "orchestrator",
                principalTable: "agent_runs",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

        migrationBuilder.AddForeignKey(
                name: "FK_external_executions_run_steps_run_step_id",
                schema: "orchestrator",
                table: "external_executions",
                column: "run_step_id",
                principalSchema: "orchestrator",
                principalTable: "run_steps",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
    }
}
