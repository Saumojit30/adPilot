using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Xunit;

namespace AdPilot.UnitTests.MembershipAccess;

/// <summary>
/// T4 guards (design §2/§6, tasks 1.1–1.3, 4.3, 6.3): permission matrix
/// cells, ungated-endpoint scan, controller role-check scan, AuditLog
/// reference scan, switch-DTO exception — each scan proven capable of
/// failing on a synthetic violation.
/// </summary>
public sealed class MembershipAccessArchitectureTests
{
    private static IReadOnlyList<(string Path, string Content)> Production =>
        TenantSourceScanRules.ReadProductionSources(ArchitectureRules.FindRepoRoot());

    // Full role × permission matrix (design §2). V/A/D/O columns.
    [Theory]
    [InlineData(Role.Viewer, Permissions.AdAccountsRead, true)]
    [InlineData(Role.Analyst, Permissions.AdAccountsRead, true)]
    [InlineData(Role.Admin, Permissions.AdAccountsRead, true)]
    [InlineData(Role.Owner, Permissions.AdAccountsRead, true)]
    [InlineData(Role.Viewer, Permissions.OrganizationsCurrentRead, true)]
    [InlineData(Role.Analyst, Permissions.OrganizationsCurrentRead, true)]
    [InlineData(Role.Admin, Permissions.OrganizationsCurrentRead, true)]
    [InlineData(Role.Owner, Permissions.OrganizationsCurrentRead, true)]
    [InlineData(Role.Viewer, Permissions.MembersRead, false)]
    [InlineData(Role.Analyst, Permissions.MembersRead, false)]
    [InlineData(Role.Admin, Permissions.MembersRead, true)]
    [InlineData(Role.Owner, Permissions.MembersRead, true)]
    [InlineData(Role.Viewer, Permissions.InvitationsManage, false)]
    [InlineData(Role.Analyst, Permissions.InvitationsManage, false)]
    [InlineData(Role.Admin, Permissions.InvitationsManage, true)]
    [InlineData(Role.Owner, Permissions.InvitationsManage, true)]
    [InlineData(Role.Viewer, Permissions.MembersRoleChange, false)]
    [InlineData(Role.Analyst, Permissions.MembersRoleChange, false)]
    [InlineData(Role.Admin, Permissions.MembersRoleChange, false)]
    [InlineData(Role.Owner, Permissions.MembersRoleChange, true)]
    [InlineData(Role.Viewer, Permissions.MembersRemove, false)]
    [InlineData(Role.Analyst, Permissions.MembersRemove, false)]
    [InlineData(Role.Admin, Permissions.MembersRemove, false)]
    [InlineData(Role.Owner, Permissions.MembersRemove, true)]
    [InlineData(Role.Viewer, Permissions.AdAccountsWrite, false)]
    [InlineData(Role.Analyst, Permissions.AdAccountsWrite, false)]
    [InlineData(Role.Admin, Permissions.AdAccountsWrite, true)]
    [InlineData(Role.Owner, Permissions.AdAccountsWrite, true)]
    [InlineData(Role.Viewer, Permissions.AdAccountsSync, false)]
    [InlineData(Role.Analyst, Permissions.AdAccountsSync, false)]
    [InlineData(Role.Admin, Permissions.AdAccountsSync, true)]
    [InlineData(Role.Owner, Permissions.AdAccountsSync, true)]
    [InlineData(Role.Viewer, Permissions.AuditRead, false)]
    [InlineData(Role.Analyst, Permissions.AuditRead, false)]
    [InlineData(Role.Admin, Permissions.AuditRead, true)]
    [InlineData(Role.Owner, Permissions.AuditRead, true)]
    [InlineData(Role.Viewer, Permissions.AnalyticsRead, true)]
    [InlineData(Role.Analyst, Permissions.AnalyticsRead, true)]
    [InlineData(Role.Admin, Permissions.AnalyticsRead, true)]
    [InlineData(Role.Owner, Permissions.AnalyticsRead, true)]
    [InlineData(Role.Viewer, Permissions.AnomaliesRead, true)]
    [InlineData(Role.Analyst, Permissions.AnomaliesRead, true)]
    [InlineData(Role.Admin, Permissions.AnomaliesRead, true)]
    [InlineData(Role.Owner, Permissions.AnomaliesRead, true)]
    [InlineData(Role.Viewer, Permissions.AnomaliesWrite, false)]
    [InlineData(Role.Analyst, Permissions.AnomaliesWrite, true)]
    [InlineData(Role.Admin, Permissions.AnomaliesWrite, true)]
    [InlineData(Role.Owner, Permissions.AnomaliesWrite, true)]
    [InlineData(Role.Viewer, Permissions.RecommendationsRead, false)]
    [InlineData(Role.Analyst, Permissions.RecommendationsRead, true)]
    [InlineData(Role.Admin, Permissions.RecommendationsRead, true)]
    [InlineData(Role.Owner, Permissions.RecommendationsRead, true)]
    [InlineData(Role.Viewer, Permissions.ReportsRead, true)]
    [InlineData(Role.Analyst, Permissions.ReportsRead, true)]
    [InlineData(Role.Admin, Permissions.ReportsRead, true)]
    [InlineData(Role.Owner, Permissions.ReportsRead, true)]
    [InlineData(Role.Viewer, Permissions.ReportsGenerate, false)]
    [InlineData(Role.Analyst, Permissions.ReportsGenerate, true)]
    [InlineData(Role.Admin, Permissions.ReportsGenerate, true)]
    [InlineData(Role.Owner, Permissions.ReportsGenerate, true)]
    [InlineData(Role.Viewer, Permissions.SimulationsRead, true)]
    [InlineData(Role.Analyst, Permissions.SimulationsRead, true)]
    [InlineData(Role.Admin, Permissions.SimulationsRead, true)]
    [InlineData(Role.Owner, Permissions.SimulationsRead, true)]
    [InlineData(Role.Viewer, Permissions.SimulationsSave, false)]
    [InlineData(Role.Analyst, Permissions.SimulationsSave, true)]
    [InlineData(Role.Admin, Permissions.SimulationsSave, true)]
    [InlineData(Role.Owner, Permissions.SimulationsSave, true)]
    public void Permission_matrix_cells(Role role, string permission, bool granted) =>
        Assert.Equal(granted, Permissions.IsGranted(role, permission));

    [Fact]
    public void No_role_grants_nothing_and_unknown_permission_grants_nothing()
    {
        Assert.False(Permissions.IsGranted(null, Permissions.AdAccountsRead));
        Assert.False(Permissions.IsGranted(Role.Owner, "no.such.permission"));
        // 15 through T14 + simulations.read/simulations.save (T16).
        Assert.Equal(17, Permissions.All.Count);
    }

    [Fact]
    public void Production_has_no_ungated_endpoint() =>
        Assert.Empty(TenantSourceScanRules.ScanUngatedEndpoints(Production));

    [Fact]
    public void Synthetic_ungated_action_is_reported()
    {
        var files = new[]
        {
            ("src/AdPilot.Api/EvilController.cs",
                "[ApiController]\n[Route(\"api/v1/evil\")]\n[Authorize]\n" +
                "public sealed class EvilController : ControllerBase\n{\n" +
                "    [HttpPost]\n" +
                "    public async Task<IActionResult> DoEvil(CancellationToken ct) => Ok();\n}"),
        };
        var violations = TenantSourceScanRules.ScanUngatedEndpoints(files);
        Assert.Single(violations);
        Assert.Contains("EvilController.DoEvil", violations[0]);
    }

    [Fact]
    public void Synthetic_policy_gated_action_is_not_reported()
    {
        var files = new[]
        {
            ("src/AdPilot.Api/GoodController.cs",
                "[ApiController]\n[Authorize(Policy = Permissions.AuditRead)]\n" +
                "public sealed class GoodController : ControllerBase\n{\n" +
                "    [HttpGet]\n" +
                "    public async Task<IActionResult> List(CancellationToken ct) => Ok();\n}"),
        };
        Assert.Empty(TenantSourceScanRules.ScanUngatedEndpoints(files));
    }

    [Fact]
    public void Production_controllers_have_no_role_checks() =>
        Assert.Empty(TenantSourceScanRules.ScanControllerRoleChecks(Production));

    [Theory]
    [InlineData("[Authorize(Roles = \"Admin\")]")]
    [InlineData("if (User.IsInRole(\"Owner\")) { }")]
    [InlineData("if (tenant.Role == Role.Admin) { }")]
    [InlineData("var required = Role.Owner;")]
    public void Synthetic_controller_role_check_is_reported(string code)
    {
        var files = new[] { ("src/AdPilot.Api/EvilController.cs", code) };
        Assert.NotEmpty(TenantSourceScanRules.ScanControllerRoleChecks(files));
    }

    [Fact]
    public void Production_audit_log_references_confined() =>
        Assert.Empty(TenantSourceScanRules.ScanAuditLogReferences(Production));

    [Theory]
    [InlineData("db.AuditLogs.Add(row);")]
    [InlineData("var row = new AuditLog { };")]
    [InlineData("var set = db.Set<AuditLog>();")]
    public void Synthetic_audit_log_reference_is_reported(string code)
    {
        var files = new[]
        {
            ("src/AdPilot.Infrastructure/Evil.cs", code),
        };
        Assert.NotEmpty(TenantSourceScanRules.ScanAuditLogReferences(files));
    }

    [Fact]
    public void Switch_dto_is_the_single_tenant_dto_exception()
    {
        var allowed = new[]
        {
            ("src/AdPilot.Application/MembershipAccess/Dtos.cs",
                "public sealed record SwitchOrganizationRequest(" +
                "Guid? OrganizationId, string? RefreshToken);"),
        };
        Assert.Empty(TenantSourceScanRules.ScanTenantFromClient(allowed));

        // A second tenant-bearing request DTO still fails the scan.
        var evil = new[]
        {
            ("src/AdPilot.Application/Evil.cs",
                "public sealed record SwitchOrganizationRequest(Guid? OrganizationId);\n" +
                "public sealed record EvilRequest(Guid OrganizationId);"),
        };
        Assert.Single(TenantSourceScanRules.ScanTenantFromClient(evil));
    }
}
