using System.Text.Json;
using System.Text.RegularExpressions;
using AdPilot.Application.Mcp;
using Xunit;

namespace AdPilot.UnitTests.Mcp;

/// <summary>
/// T12 architecture scans (design §9): no tenant/org/user/role tool
/// argument, no raw SQL/Dapper in the Mcp host, no credential-named
/// output fields — each proven capable of failing synthetically.
/// </summary>
public sealed partial class McpArchitectureTests
{
    private static IReadOnlyList<(string Path, string Content)> McpSources =>
        TenantSourceScanRules.ReadProductionSources(ArchitectureRules.FindRepoRoot())
            .Where(f => f.Path.Contains(
                $"AdPilot.Mcp{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .ToList();

    [Fact]
    public void ToolSchemas_DeclareNoTenantArgument()
    {
        foreach (var tool in McpToolCatalog.All)
        {
            using var schema = JsonDocument.Parse(tool.InputSchemaJson);
            Assert.False(
                schema.RootElement.GetProperty("additionalProperties")
                    .GetBoolean(),
                $"{tool.Name} must forbid additional properties");
            foreach (var property in schema.RootElement
                         .GetProperty("properties").EnumerateObject())
            {
                Assert.False(
                    IsTenantArgument(property.Name),
                    $"{tool.Name} declares tenant argument {property.Name}");
            }

            Assert.DoesNotContain(
                tool.AllowedArguments, IsTenantArgument);
        }
    }

    [Fact]
    public void SyntheticTenantArgument_IsReported()
    {
        Assert.True(IsTenantArgument("organizationId"));
        Assert.True(IsTenantArgument("tenant_id"));
        Assert.True(IsTenantArgument("userId"));
        Assert.True(IsTenantArgument("role"));
        Assert.False(IsTenantArgument("dateFrom"));
    }

    private static bool IsTenantArgument(string name) =>
        TenantArgumentRegex().IsMatch(name);

    [GeneratedRegex(
        "^(organization|organisation|tenant|org|user|role)(Id|_id)?$",
        RegexOptions.IgnoreCase)]
    private static partial Regex TenantArgumentRegex();

    [Fact]
    public void McpHost_HasNoRawSqlOrDapper()
    {
        Assert.NotEmpty(McpSources);
        Assert.Empty(TenantSourceScanRules.ScanRawSql(McpSources));
    }

    [Fact]
    public void SyntheticRawSqlInMcp_IsReported()
    {
        var files = new[]
        {
            ("src/AdPilot.Mcp/Evil.cs",
                "var x = db.Database.SqlQueryRaw<int>(\"SELECT 1\");"),
        };
        Assert.NotEmpty(TenantSourceScanRules.ScanRawSql(files));
    }

    [Fact]
    public void ToolOutputs_HaveNoCredentialNamedFields()
    {
        // Output shaping lives in McpToolService; scan its JsonObject
        // keys for credential/token/password field names.
        var root = ArchitectureRules.FindRepoRoot();
        var content = File.ReadAllText(Path.Combine(
            root, "src", "AdPilot.Application", "Mcp", "McpToolService.cs"));
        Assert.Empty(ScanCredentialFields(content));
    }

    [Fact]
    public void SyntheticCredentialField_IsReported()
    {
        var content = """["encryptedCredential"] = item.Secret,""";
        Assert.NotEmpty(ScanCredentialFields(content));
    }

    private static IReadOnlyList<string> ScanCredentialFields(string content) =>
        CredentialFieldRegex().Matches(content)
            .Select(m => $"credential-named output field {m.Value}")
            .ToList();

    [GeneratedRegex(
        """\["\w*(credential|password|secret|token)\w*"\]\s*=""",
        RegexOptions.IgnoreCase)]
    private static partial Regex CredentialFieldRegex();
}
