using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiControlCenter.Integrations.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddOpenClawInternalBindings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "openclaw_device_credentials",
            schema: "integrations",
            columns: table => new
            {
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RuntimeConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                CredentialVersion = table.Column<int>(type: "integer", nullable: false),
                EndpointHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProtectedMaterial = table.Column<string>(type: "text", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_openclaw_device_credentials", x => new { x.OwnerUserId, x.RuntimeConnectionId, x.CredentialVersion });
                table.ForeignKey(
                    name: "FK_openclaw_device_credentials_agent_runtime_connections_Runti~",
                    column: x => x.RuntimeConnectionId,
                    principalSchema: "integrations",
                    principalTable: "agent_runtime_connections",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "openclaw_execution_bindings",
            schema: "integrations",
            columns: table => new
            {
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RuntimeConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                ExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                EndpointHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                CredentialVersion = table.Column<int>(type: "integer", nullable: false),
                ClaimToken = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                UpstreamRunId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ReceiptTurnId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ResultJson = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_openclaw_execution_bindings", x => new { x.OwnerUserId, x.RuntimeConnectionId, x.ExecutionId });
                table.ForeignKey(
                    name: "FK_openclaw_execution_bindings_agent_runtime_connections_Runti~",
                    column: x => x.RuntimeConnectionId,
                    principalSchema: "integrations",
                    principalTable: "agent_runtime_connections",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_openclaw_device_credentials_RuntimeConnectionId",
            schema: "integrations",
            table: "openclaw_device_credentials",
            column: "RuntimeConnectionId");

        migrationBuilder.CreateIndex(
            name: "IX_openclaw_execution_bindings_OwnerUserId_RuntimeConnectionI~1",
            schema: "integrations",
            table: "openclaw_execution_bindings",
            columns: ["OwnerUserId", "RuntimeConnectionId", "UpstreamRunId"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_openclaw_execution_bindings_OwnerUserId_RuntimeConnectionId~",
            schema: "integrations",
            table: "openclaw_execution_bindings",
            columns: ["OwnerUserId", "RuntimeConnectionId", "IdempotencyKey"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_openclaw_execution_bindings_RuntimeConnectionId",
            schema: "integrations",
            table: "openclaw_execution_bindings",
            column: "RuntimeConnectionId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "openclaw_device_credentials",
            schema: "integrations");

        migrationBuilder.DropTable(
            name: "openclaw_execution_bindings",
            schema: "integrations");
    }
}
