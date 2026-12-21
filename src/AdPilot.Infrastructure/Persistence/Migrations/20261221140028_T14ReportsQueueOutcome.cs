using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class T14ReportsQueueOutcome : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ReportToolCall_OrganizationId_ReportId",
                table: "ReportToolCall");

            migrationBuilder.AddColumn<string>(
                name: "Outcome",
                table: "ReportToolCall",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "Sequence",
                table: "ReportToolCall",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "Report",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CitationsJson",
                table: "Report",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                table: "Report",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StartedUtc",
                table: "Report",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ViolationsJson",
                table: "Report",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_ReportToolCall_Org_Report_Sequence",
                table: "ReportToolCall",
                columns: new[] { "OrganizationId", "ReportId", "Sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_ReportToolCall_Org_Report_Sequence",
                table: "ReportToolCall");

            migrationBuilder.DropColumn(
                name: "Outcome",
                table: "ReportToolCall");

            migrationBuilder.DropColumn(
                name: "Sequence",
                table: "ReportToolCall");

            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "Report");

            migrationBuilder.DropColumn(
                name: "CitationsJson",
                table: "Report");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "Report");

            migrationBuilder.DropColumn(
                name: "StartedUtc",
                table: "Report");

            migrationBuilder.DropColumn(
                name: "ViolationsJson",
                table: "Report");

            migrationBuilder.CreateIndex(
                name: "IX_ReportToolCall_OrganizationId_ReportId",
                table: "ReportToolCall",
                columns: new[] { "OrganizationId", "ReportId" });
        }
    }
}
