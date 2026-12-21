using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class T10AnomalyDedupeSnooze : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Anomaly_OrganizationId_CampaignId",
                table: "Anomaly");

            migrationBuilder.AddColumn<DateTime>(
                name: "SnoozedUntilUtc",
                table: "Anomaly",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_Anomaly_Dedupe",
                table: "Anomaly",
                columns: new[] { "OrganizationId", "CampaignId", "MetricName", "MetricDate" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Anomaly_Dedupe",
                table: "Anomaly");

            migrationBuilder.DropColumn(
                name: "SnoozedUntilUtc",
                table: "Anomaly");

            migrationBuilder.CreateIndex(
                name: "IX_Anomaly_OrganizationId_CampaignId",
                table: "Anomaly",
                columns: new[] { "OrganizationId", "CampaignId" });
        }
    }
}
