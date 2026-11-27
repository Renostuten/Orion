using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orion.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LocalDevelopment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "AutomationId",
                table: "Executions",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "BenchmarkId",
                table: "Executions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DeveloperBatchId",
                table: "Executions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeveloperPhase",
                table: "Executions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeveloperResult",
                table: "Executions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeveloperSpec",
                table: "Executions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeveloperSummary",
                table: "Executions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Executions_BenchmarkId_QueuedAt",
                table: "Executions",
                columns: new[] { "BenchmarkId", "QueuedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Executions_DeveloperBatchId",
                table: "Executions",
                column: "DeveloperBatchId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Executions_Owner",
                table: "Executions",
                sql: "(\"Kind\" = 2 AND \"AutomationId\" IS NULL AND \"DeveloperSpec\" IS NOT NULL) OR (\"Kind\" <> 2 AND \"AutomationId\" IS NOT NULL AND \"DeveloperSpec\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "Executions" WHERE "Kind" = 2) THEN
                        RAISE EXCEPTION 'Back up and explicitly archive developer executions before downgrading.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_Executions_BenchmarkId_QueuedAt",
                table: "Executions");

            migrationBuilder.DropIndex(
                name: "IX_Executions_DeveloperBatchId",
                table: "Executions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Executions_Owner",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "BenchmarkId",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "DeveloperBatchId",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "DeveloperPhase",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "DeveloperResult",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "DeveloperSpec",
                table: "Executions");

            migrationBuilder.DropColumn(
                name: "DeveloperSummary",
                table: "Executions");

            migrationBuilder.AlterColumn<Guid>(
                name: "AutomationId",
                table: "Executions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
