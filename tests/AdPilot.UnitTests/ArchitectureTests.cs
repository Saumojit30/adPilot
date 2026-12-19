using Xunit;

namespace AdPilot.UnitTests;

public sealed class ArchitectureTests
{
    [Fact]
    public void Source_projects_obey_the_dependency_rule()
    {
        var graph = ArchitectureRules.ReadSourceGraph(ArchitectureRules.FindRepoRoot());

        // All six src projects must be present, or the check would pass vacuously.
        Assert.Equal(6, graph.Count);
        Assert.Empty(ArchitectureRules.Validate(graph));
    }

    [Fact]
    public void Domain_has_no_project_or_package_references()
    {
        var root = ArchitectureRules.FindRepoRoot();
        var csproj = File.ReadAllText(
            Path.Combine(root, "src", "AdPilot.Domain", "AdPilot.Domain.csproj"));
        Assert.DoesNotContain("ProjectReference", csproj.Replace("<!--", string.Empty)
            .Replace("-->", string.Empty).Replace("No package or project references", string.Empty));
        Assert.DoesNotContain("PackageReference", csproj);
    }

    // Proof the checker can actually fail: synthetic forbidden graphs.
    [Theory]
    [InlineData("AdPilot.Domain", "AdPilot.Infrastructure")]
    [InlineData("AdPilot.Application", "AdPilot.Api")]
    [InlineData("AdPilot.Infrastructure", "AdPilot.Api")]
    [InlineData("AdPilot.Api", "AdPilot.Domain")] // direct Domain ref bypasses Application
    [InlineData("AdPilot.Worker", "AdPilot.Mcp")]
    public void Forbidden_reference_is_reported(string project, string forbidden)
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>
        {
            [project] = [forbidden],
        };
        var violations = ArchitectureRules.Validate(graph);
        Assert.Single(violations);
        Assert.Contains(forbidden, violations[0]);
    }

    [Fact]
    public void Allowed_graph_has_no_violations()
    {
        var graph = ArchitectureRules.AllowedReferences.ToDictionary(
            kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.ToList());
        Assert.Empty(ArchitectureRules.Validate(graph));
    }
}
