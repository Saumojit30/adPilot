using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class T4RolesInvitationsAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OrganizationId",
                table: "RefreshToken",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InvitedByUserId",
                table: "Invitation",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RevokedUtc",
                table: "Invitation",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "InvitationTokenIndex",
                columns: table => new
                {
                    TokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    InvitationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvitationTokenIndex", x => x.TokenHash);
                });

            migrationBuilder.CreateIndex(
                name: "UX_Invitation_Pending",
                table: "Invitation",
                columns: new[] { "OrganizationId", "Email" },
                unique: true,
                filter: "[AcceptedUtc] IS NULL AND [RevokedUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_InvitationTokenIndex_InvitationId",
                table: "InvitationTokenIndex",
                column: "InvitationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InvitationTokenIndex");

            migrationBuilder.DropIndex(
                name: "UX_Invitation_Pending",
                table: "Invitation");

            migrationBuilder.DropColumn(
                name: "OrganizationId",
                table: "RefreshToken");

            migrationBuilder.DropColumn(
                name: "InvitedByUserId",
                table: "Invitation");

            migrationBuilder.DropColumn(
                name: "RevokedUtc",
                table: "Invitation");
        }
    }
}
