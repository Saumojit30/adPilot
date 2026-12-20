using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class T6IngestionNormalization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SyncRun_Status",
                table: "SyncRun");

            migrationBuilder.CreateIndex(
                name: "UX_SyncRun_ActivePerAccount",
                table: "SyncRun",
                column: "AdAccountId",
                unique: true,
                filter: "[Status] IN ('Queued', 'Running')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SyncRun_Status",
                table: "SyncRun",
                sql: "[Status] IN ('Queued', 'Running', 'Succeeded', 'Failed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_SyncRun_ActivePerAccount",
                table: "SyncRun");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SyncRun_Status",
                table: "SyncRun");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SyncRun_Status",
                table: "SyncRun",
                sql: "[Status] IN ('Running', 'Succeeded', 'Failed')");
        }
    }
}
