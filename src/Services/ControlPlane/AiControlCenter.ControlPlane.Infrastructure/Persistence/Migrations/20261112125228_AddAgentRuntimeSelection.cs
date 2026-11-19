using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.ControlPlane.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddAgentRuntimeSelection : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "runtime_connection_id",
            schema: "control_plane",
            table: "agent_definitions",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "runtime_type",
            schema: "control_plane",
            table: "agent_definitions",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "NativeOpenAI");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "runtime_connection_id",
            schema: "control_plane",
            table: "agent_definitions");

        migrationBuilder.DropColumn(
            name: "runtime_type",
            schema: "control_plane",
            table: "agent_definitions");
    }
}
