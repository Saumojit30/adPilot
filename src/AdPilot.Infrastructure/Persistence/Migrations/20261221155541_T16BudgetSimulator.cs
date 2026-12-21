using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class T16BudgetSimulator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BudgetSimulationScenario",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    WindowDays = table.Column<int>(type: "int", nullable: false),
                    FromDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ToDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Currency = table.Column<string>(type: "char(3)", fixedLength: true, maxLength: 3, nullable: false),
                    TotalDailyBudget = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Mode = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    ModelVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AllocationsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    BaselineJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ProjectedJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    WarningsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    DecidedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DecidedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BudgetSimulationScenario", x => x.Id);
                    table.UniqueConstraint("AK_BudgetSimulationScenario_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_BudgetSimulationScenario_DateRange", "[ToDate] >= [FromDate]");
                    table.CheckConstraint("CK_BudgetSimulationScenario_Mode", "[Mode] IN ('Custom', 'Optimize')");
                    table.CheckConstraint("CK_BudgetSimulationScenario_Status", "[Status] IN ('Saved', 'Accepted', 'Rejected')");
                    table.CheckConstraint("CK_BudgetSimulationScenario_TotalDailyBudget", "[TotalDailyBudget] > 0");
                    table.CheckConstraint("CK_BudgetSimulationScenario_WindowDays", "[WindowDays] IN (30, 60, 90)");
                    table.ForeignKey(
                        name: "FK_BudgetSimulationScenario_AppUser_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "AppUser",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_BudgetSimulationScenario_AppUser_DecidedBy",
                        column: x => x.DecidedBy,
                        principalTable: "AppUser",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_BudgetSimulationScenario_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BudgetSimulationScenario_CreatedBy",
                table: "BudgetSimulationScenario",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_BudgetSimulationScenario_DecidedBy",
                table: "BudgetSimulationScenario",
                column: "DecidedBy");

            migrationBuilder.CreateIndex(
                name: "IX_BudgetSimulationScenario_Org_Created",
                table: "BudgetSimulationScenario",
                columns: new[] { "OrganizationId", "CreatedUtc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_BudgetSimulationScenario_Org_Status",
                table: "BudgetSimulationScenario",
                columns: new[] { "OrganizationId", "Status" });

            // RLS for the new tenant table (design §7): policy grows
            // 14 FILTER / 28 BLOCK -> 15 / 30.
            migrationBuilder.Sql(
                TenantRlsSql.AddTablePredicatesSql("BudgetSimulationScenario"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                TenantRlsSql.DropTablePredicatesSql("BudgetSimulationScenario"));

            migrationBuilder.DropTable(
                name: "BudgetSimulationScenario");
        }
    }
}
