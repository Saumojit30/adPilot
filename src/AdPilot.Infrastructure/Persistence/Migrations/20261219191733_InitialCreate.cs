using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AppUser",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    PasswordHash = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppUser", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Organization",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ReportingCurrency = table.Column<string>(type: "char(3)", fixedLength: true, maxLength: 3, nullable: false),
                    Sensitivity = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Organization", x => x.Id);
                    table.CheckConstraint("CK_Organization_Sensitivity", "[Sensitivity] IN ('Low', 'Medium', 'High')");
                });

            migrationBuilder.CreateTable(
                name: "RefreshToken",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RevokedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReplacedById = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefreshToken", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RefreshToken_AppUser_UserId",
                        column: x => x.UserId,
                        principalTable: "AppUser",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RefreshToken_RefreshToken_ReplacedById",
                        column: x => x.ReplacedById,
                        principalTable: "RefreshToken",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "AdAccount",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    ExternalAccountId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Currency = table.Column<string>(type: "char(3)", fixedLength: true, maxLength: 3, nullable: false),
                    EncryptedCredential = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    LastSyncUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdAccount", x => x.Id);
                    table.UniqueConstraint("AK_AdAccount_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_AdAccount_Channel", "[Channel] IN ('Google', 'Meta', 'Amazon')");
                    table.CheckConstraint("CK_AdAccount_Status", "[Status] IN ('Connected', 'Disconnected', 'Error')");
                    table.ForeignKey(
                        name: "FK_AdAccount_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AuditLog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Action = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Target = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    DetailJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CorrelationId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditLog", x => x.Id);
                    table.UniqueConstraint("AK_AuditLog_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.ForeignKey(
                        name: "FK_AuditLog_AppUser_UserId",
                        column: x => x.UserId,
                        principalTable: "AppUser",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_AuditLog_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BudgetPlan",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    TotalBudget = table.Column<decimal>(type: "decimal(18,4)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BudgetPlan", x => x.Id);
                    table.UniqueConstraint("AK_BudgetPlan_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_BudgetPlan_Period", "[PeriodEnd] >= [PeriodStart]");
                    table.CheckConstraint("CK_BudgetPlan_TotalBudget", "[TotalBudget] >= 0");
                    table.ForeignKey(
                        name: "FK_BudgetPlan_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Invitation",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Role = table.Column<string>(type: "nvarchar(7)", maxLength: 7, nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    AcceptedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Invitation", x => x.Id);
                    table.UniqueConstraint("AK_Invitation_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_Invitation_Role", "[Role] IN ('Owner', 'Admin', 'Analyst', 'Viewer')");
                    table.ForeignKey(
                        name: "FK_Invitation_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Membership",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<string>(type: "nvarchar(7)", maxLength: 7, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Membership", x => new { x.UserId, x.OrganizationId });
                    table.CheckConstraint("CK_Membership_Role", "[Role] IN ('Owner', 'Admin', 'Analyst', 'Viewer')");
                    table.ForeignKey(
                        name: "FK_Membership_AppUser_UserId",
                        column: x => x.UserId,
                        principalTable: "AppUser",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Membership_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Report",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Prompt = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    FromDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ToDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(9)", maxLength: 9, nullable: false),
                    ContentMarkdown = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ModelName = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    PromptVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Report", x => x.Id);
                    table.UniqueConstraint("AK_Report_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_Report_DateRange", "[ToDate] >= [FromDate]");
                    table.CheckConstraint("CK_Report_Status", "[Status] IN ('Queued', 'Running', 'Completed', 'Failed')");
                    table.ForeignKey(
                        name: "FK_Report_AppUser_RequestedBy",
                        column: x => x.RequestedBy,
                        principalTable: "AppUser",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Report_Organization_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organization",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Campaign",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AdAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    ExternalCampaignId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    DailyBudget = table.Column<decimal>(type: "decimal(18,4)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Campaign", x => x.Id);
                    table.UniqueConstraint("AK_Campaign_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_Campaign_Channel", "[Channel] IN ('Google', 'Meta', 'Amazon')");
                    table.CheckConstraint("CK_Campaign_DailyBudget", "[DailyBudget] IS NULL OR [DailyBudget] >= 0");
                    table.CheckConstraint("CK_Campaign_Status", "[Status] IN ('Active', 'Paused', 'Archived')");
                    table.ForeignKey(
                        name: "FK_Campaign_AdAccount_OrganizationId_AdAccountId",
                        columns: x => new { x.OrganizationId, x.AdAccountId },
                        principalTable: "AdAccount",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SyncRun",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AdAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FromDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ToDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(9)", maxLength: 9, nullable: false),
                    StartedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    FinishedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RowsUpserted = table.Column<int>(type: "int", nullable: false),
                    Error = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncRun", x => x.Id);
                    table.UniqueConstraint("AK_SyncRun_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_SyncRun_DateRange", "[ToDate] >= [FromDate]");
                    table.CheckConstraint("CK_SyncRun_RowsUpserted", "[RowsUpserted] >= 0");
                    table.CheckConstraint("CK_SyncRun_Status", "[Status] IN ('Running', 'Succeeded', 'Failed')");
                    table.ForeignKey(
                        name: "FK_SyncRun_AdAccount_OrganizationId_AdAccountId",
                        columns: x => new { x.OrganizationId, x.AdAccountId },
                        principalTable: "AdAccount",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BudgetChannelLimit",
                columns: table => new
                {
                    PlanId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    MinAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    MaxAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BudgetChannelLimit", x => new { x.OrganizationId, x.PlanId, x.Channel });
                    table.CheckConstraint("CK_BudgetChannelLimit_Channel", "[Channel] IN ('Google', 'Meta', 'Amazon')");
                    table.CheckConstraint("CK_BudgetChannelLimit_MaxAmount", "[MaxAmount] IS NULL OR [MaxAmount] >= 0");
                    table.CheckConstraint("CK_BudgetChannelLimit_MinAmount", "[MinAmount] IS NULL OR [MinAmount] >= 0");
                    table.CheckConstraint("CK_BudgetChannelLimit_MinLeMax", "[MinAmount] IS NULL OR [MaxAmount] IS NULL OR [MinAmount] <= [MaxAmount]");
                    table.ForeignKey(
                        name: "FK_BudgetChannelLimit_BudgetPlan_OrganizationId_PlanId",
                        columns: x => new { x.OrganizationId, x.PlanId },
                        principalTable: "BudgetPlan",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Recommendation",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PlanId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FromChannel = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    ToChannel = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    ExpectedImpactLow = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    ExpectedImpactHigh = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    DecidedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DecidedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Recommendation", x => x.Id);
                    table.UniqueConstraint("AK_Recommendation_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_Recommendation_Amount", "[Amount] >= 0");
                    table.CheckConstraint("CK_Recommendation_DifferentChannels", "[FromChannel] <> [ToChannel]");
                    table.CheckConstraint("CK_Recommendation_FromChannel", "[FromChannel] IN ('Google', 'Meta', 'Amazon')");
                    table.CheckConstraint("CK_Recommendation_Status", "[Status] IN ('Pending', 'Accepted', 'Rejected')");
                    table.CheckConstraint("CK_Recommendation_ToChannel", "[ToChannel] IN ('Google', 'Meta', 'Amazon')");
                    table.ForeignKey(
                        name: "FK_Recommendation_AppUser_DecidedBy",
                        column: x => x.DecidedBy,
                        principalTable: "AppUser",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Recommendation_BudgetPlan_OrganizationId_PlanId",
                        columns: x => new { x.OrganizationId, x.PlanId },
                        principalTable: "BudgetPlan",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportToolCall",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReportId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ToolName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ArgumentsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ResultHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    RowCount = table.Column<int>(type: "int", nullable: false),
                    LatencyMs = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportToolCall", x => x.Id);
                    table.UniqueConstraint("AK_ReportToolCall_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_ReportToolCall_LatencyMs", "[LatencyMs] >= 0");
                    table.CheckConstraint("CK_ReportToolCall_RowCount", "[RowCount] >= 0");
                    table.ForeignKey(
                        name: "FK_ReportToolCall_Report_OrganizationId_ReportId",
                        columns: x => new { x.OrganizationId, x.ReportId },
                        principalTable: "Report",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Anomaly",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CampaignId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MetricName = table.Column<string>(type: "nvarchar(15)", maxLength: 15, nullable: false),
                    MetricDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Observed = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Expected = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Score = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Severity = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    Explanation = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    ResolvedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ResolvedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Anomaly", x => x.Id);
                    table.UniqueConstraint("AK_Anomaly_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_Anomaly_MetricName", "[MetricName] IN ('Spend', 'Impressions', 'Clicks', 'Conversions', 'ConversionValue', 'Ctr', 'Cpc', 'Cpa', 'Roas')");
                    table.CheckConstraint("CK_Anomaly_Score", "[Score] >= 0");
                    table.CheckConstraint("CK_Anomaly_Severity", "[Severity] IN ('Low', 'Medium', 'High')");
                    table.CheckConstraint("CK_Anomaly_Status", "[Status] IN ('Open', 'Acknowledged', 'Snoozed', 'Dismissed')");
                    table.ForeignKey(
                        name: "FK_Anomaly_AppUser_ResolvedBy",
                        column: x => x.ResolvedBy,
                        principalTable: "AppUser",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Anomaly_Campaign_OrganizationId_CampaignId",
                        columns: x => new { x.OrganizationId, x.CampaignId },
                        principalTable: "Campaign",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DailyCampaignMetric",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CampaignId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MetricDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Spend = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Currency = table.Column<string>(type: "char(3)", fixedLength: true, maxLength: 3, nullable: false),
                    FxRate = table.Column<decimal>(type: "decimal(18,8)", nullable: false, defaultValue: 1m),
                    Impressions = table.Column<long>(type: "bigint", nullable: false),
                    Clicks = table.Column<long>(type: "bigint", nullable: false),
                    Conversions = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    ConversionValue = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    SyncRunId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LoadedUtc = table.Column<DateTime>(type: "datetime2", nullable: false, defaultValueSql: "SYSUTCDATETIME()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DailyCampaignMetric", x => x.Id);
                    table.UniqueConstraint("AK_DailyCampaignMetric_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.CheckConstraint("CK_Metric_Clicks", "[Clicks] >= 0");
                    table.CheckConstraint("CK_Metric_ClicksLeImpressions", "[Clicks] <= [Impressions]");
                    table.CheckConstraint("CK_Metric_Conversions", "[Conversions] >= 0");
                    table.CheckConstraint("CK_Metric_ConversionValue", "[ConversionValue] >= 0");
                    table.CheckConstraint("CK_Metric_FxRate", "[FxRate] > 0");
                    table.CheckConstraint("CK_Metric_Impressions", "[Impressions] >= 0");
                    table.CheckConstraint("CK_Metric_Spend", "[Spend] >= 0");
                    table.ForeignKey(
                        name: "FK_DailyCampaignMetric_Campaign_OrganizationId_CampaignId",
                        columns: x => new { x.OrganizationId, x.CampaignId },
                        principalTable: "Campaign",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DailyCampaignMetric_SyncRun_OrganizationId_SyncRunId",
                        columns: x => new { x.OrganizationId, x.SyncRunId },
                        principalTable: "SyncRun",
                        principalColumns: new[] { "OrganizationId", "Id" });
                });

            migrationBuilder.CreateTable(
                name: "RawIngestion",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SyncRunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ReceivedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RawIngestion", x => x.Id);
                    table.UniqueConstraint("AK_RawIngestion_OrganizationId_Id", x => new { x.OrganizationId, x.Id });
                    table.ForeignKey(
                        name: "FK_RawIngestion_SyncRun_OrganizationId_SyncRunId",
                        columns: x => new { x.OrganizationId, x.SyncRunId },
                        principalTable: "SyncRun",
                        principalColumns: new[] { "OrganizationId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "UX_AdAccount_External",
                table: "AdAccount",
                columns: new[] { "OrganizationId", "Channel", "ExternalAccountId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Anomaly_Org_Status",
                table: "Anomaly",
                columns: new[] { "OrganizationId", "Status", "MetricDate" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_Anomaly_OrganizationId_CampaignId",
                table: "Anomaly",
                columns: new[] { "OrganizationId", "CampaignId" });

            migrationBuilder.CreateIndex(
                name: "IX_Anomaly_ResolvedBy",
                table: "Anomaly",
                column: "ResolvedBy");

            migrationBuilder.CreateIndex(
                name: "UX_AppUser_Email",
                table: "AppUser",
                column: "Email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuditLog_Org_Created",
                table: "AuditLog",
                columns: new[] { "OrganizationId", "CreatedUtc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_AuditLog_UserId",
                table: "AuditLog",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "UX_Campaign_External",
                table: "Campaign",
                columns: new[] { "OrganizationId", "AdAccountId", "ExternalCampaignId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DailyCampaignMetric_OrganizationId_SyncRunId",
                table: "DailyCampaignMetric",
                columns: new[] { "OrganizationId", "SyncRunId" });

            migrationBuilder.CreateIndex(
                name: "IX_Metric_Org_Date",
                table: "DailyCampaignMetric",
                columns: new[] { "OrganizationId", "MetricDate" })
                .Annotation("SqlServer:Include", new[] { "Spend", "Clicks", "Impressions", "Conversions", "ConversionValue" });

            migrationBuilder.CreateIndex(
                name: "UX_Metric_Natural",
                table: "DailyCampaignMetric",
                columns: new[] { "OrganizationId", "CampaignId", "MetricDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Membership_OrganizationId",
                table: "Membership",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "UX_Membership",
                table: "Membership",
                columns: new[] { "UserId", "OrganizationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RawIngestion_OrganizationId_SyncRunId",
                table: "RawIngestion",
                columns: new[] { "OrganizationId", "SyncRunId" });

            migrationBuilder.CreateIndex(
                name: "IX_Recommendation_DecidedBy",
                table: "Recommendation",
                column: "DecidedBy");

            migrationBuilder.CreateIndex(
                name: "IX_Recommendation_OrganizationId_PlanId",
                table: "Recommendation",
                columns: new[] { "OrganizationId", "PlanId" });

            migrationBuilder.CreateIndex(
                name: "IX_RefreshToken_ReplacedById",
                table: "RefreshToken",
                column: "ReplacedById");

            migrationBuilder.CreateIndex(
                name: "IX_RefreshToken_UserId",
                table: "RefreshToken",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "UX_RefreshToken_TokenHash",
                table: "RefreshToken",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Report_Org_Created",
                table: "Report",
                columns: new[] { "OrganizationId", "CreatedUtc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_Report_RequestedBy",
                table: "Report",
                column: "RequestedBy");

            migrationBuilder.CreateIndex(
                name: "IX_ReportToolCall_OrganizationId_ReportId",
                table: "ReportToolCall",
                columns: new[] { "OrganizationId", "ReportId" });

            migrationBuilder.CreateIndex(
                name: "IX_SyncRun_OrganizationId_AdAccountId",
                table: "SyncRun",
                columns: new[] { "OrganizationId", "AdAccountId" });

            // Row-level security (T1, NFR-1, ADR-002, ADR-009): protected
            // table lists are generated from the EF model (ITenantOwned /
            // IBridgeTenantOwned), not hand-listed, so a new tenant table
            // cannot be forgotten. Membership is dual-predicate: FILTER
            // allows org OR user context (login bootstrap), BLOCKs stay
            // org-only. Each statement is its own batch (CREATE SCHEMA /
            // CREATE FUNCTION must come first). This migration has never
            // been applied anywhere, so the dual-predicate change amends
            // it in place rather than adding a second migration.
            migrationBuilder.Sql(TenantRlsSql.CreateSchemaSql);
            migrationBuilder.Sql(TenantRlsSql.CreatePredicateFunctionSql);
            migrationBuilder.Sql(TenantRlsSql.CreateMembershipPredicateFunctionSql);
            // T16: BudgetSimulationScenario is created by a later
            // migration, so it cannot be in this policy on a fresh
            // database; its migration ALTERs the policy to add its
            // predicates (15 FILTER / 30 BLOCK from then on).
            var initialTables = TenantRlsSql.RlsTablesFromModel();
            migrationBuilder.Sql(TenantRlsSql.CreatePolicySql(new RlsTableSet(
                initialTables.TenantTables
                    .Where(table => table != "BudgetSimulationScenario")
                    .ToList(),
                initialTables.BridgeTables)));
            migrationBuilder.Sql(TenantRlsSql.AuditLogGrantSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Drop RLS before the tables it protects (reverse of Up).
            migrationBuilder.Sql(TenantRlsSql.DropPolicySql);
            migrationBuilder.Sql(TenantRlsSql.DropPredicateFunctionsSql);
            migrationBuilder.Sql(TenantRlsSql.DropSchemaSql);

            migrationBuilder.DropTable(
                name: "Anomaly");

            migrationBuilder.DropTable(
                name: "AuditLog");

            migrationBuilder.DropTable(
                name: "BudgetChannelLimit");

            migrationBuilder.DropTable(
                name: "DailyCampaignMetric");

            migrationBuilder.DropTable(
                name: "Invitation");

            migrationBuilder.DropTable(
                name: "Membership");

            migrationBuilder.DropTable(
                name: "RawIngestion");

            migrationBuilder.DropTable(
                name: "Recommendation");

            migrationBuilder.DropTable(
                name: "RefreshToken");

            migrationBuilder.DropTable(
                name: "ReportToolCall");

            migrationBuilder.DropTable(
                name: "Campaign");

            migrationBuilder.DropTable(
                name: "SyncRun");

            migrationBuilder.DropTable(
                name: "BudgetPlan");

            migrationBuilder.DropTable(
                name: "Report");

            migrationBuilder.DropTable(
                name: "AdAccount");

            migrationBuilder.DropTable(
                name: "AppUser");

            migrationBuilder.DropTable(
                name: "Organization");
        }
    }
}
