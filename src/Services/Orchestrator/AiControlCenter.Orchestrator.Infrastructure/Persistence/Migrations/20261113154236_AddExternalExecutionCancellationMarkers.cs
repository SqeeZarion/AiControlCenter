using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Orchestrator.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddExternalExecutionCancellationMarkers : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "cancellation_confirmed_at",
            schema: "orchestrator",
            table: "external_executions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "cancellation_requested_at",
            schema: "orchestrator",
            table: "external_executions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_external_executions_cancellation",
            schema: "orchestrator",
            table: "external_executions",
            sql: "cancellation_confirmed_at IS NULL OR (cancellation_requested_at IS NOT NULL AND cancellation_confirmed_at >= cancellation_requested_at)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_external_executions_cancellation",
            schema: "orchestrator",
            table: "external_executions");

        migrationBuilder.DropColumn(
            name: "cancellation_confirmed_at",
            schema: "orchestrator",
            table: "external_executions");

        migrationBuilder.DropColumn(
            name: "cancellation_requested_at",
            schema: "orchestrator",
            table: "external_executions");
    }
}
