using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class T7AnalyticsIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Metric_Org_Date",
                table: "DailyCampaignMetric");

            migrationBuilder.CreateIndex(
                name: "IX_Metric_Org_Date",
                table: "DailyCampaignMetric",
                columns: new[] { "OrganizationId", "MetricDate" })
                .Annotation("SqlServer:Include", new[] { "Spend", "Clicks", "Impressions", "Conversions", "ConversionValue", "FxRate", "CampaignId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Metric_Org_Date",
                table: "DailyCampaignMetric");

            migrationBuilder.CreateIndex(
                name: "IX_Metric_Org_Date",
                table: "DailyCampaignMetric",
                columns: new[] { "OrganizationId", "MetricDate" })
                .Annotation("SqlServer:Include", new[] { "Spend", "Clicks", "Impressions", "Conversions", "ConversionValue" });
        }
    }
}
