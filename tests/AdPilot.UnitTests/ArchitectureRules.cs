using System.Xml.Linq;

namespace AdPilot.UnitTests;

/// <summary>
/// The dependency rule from architecture.md section 2, as executable checks:
/// references point inward only. Api/Worker/Mcp -> Infrastructure+Application;
/// Infrastructure -> Application; Application -> Domain; Domain -> nothing.
/// </summary>
public static class ArchitectureRules
{
    public static readonly IReadOnlyDictionary<string, string[]> AllowedReferences =
        new Dictionary<string, string[]>
        {
            ["AdPilot.Domain"] = [],
            ["AdPilot.Application"] = ["AdPilot.Domain"],
            ["AdPilot.Infrastructure"] = ["AdPilot.Application"],
            ["AdPilot.Api"] = ["AdPilot.Infrastructure", "AdPilot.Application"],
            ["AdPilot.Worker"] = ["AdPilot.Infrastructure", "AdPilot.Application"],
            ["AdPilot.Mcp"] = ["AdPilot.Infrastructure", "AdPilot.Application"],
        };

    /// <summary>Returns one violation string per forbidden reference; empty means clean.</summary>
    public static IReadOnlyList<string> Validate(
        IReadOnlyDictionary<string, IReadOnlyList<string>> projectReferences)
    {
        var violations = new List<string>();
        foreach (var (project, references) in projectReferences)
        {
            if (!AllowedReferences.TryGetValue(project, out var allowed))
            {
                continue; // test projects are not governed by the src dependency rule
            }

            foreach (var reference in references)
            {
                if (!allowed.Contains(reference))
                {
                    violations.Add(
                        $"{project} -> {reference} is forbidden " +
                        $"(allowed: {(allowed.Length == 0 ? "none" : string.Join(", ", allowed))})");
                }
            }
        }

        return violations;
    }

    /// <summary>Reads ProjectReference items from every src/*.csproj under the repo root.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadSourceGraph(string repoRoot)
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var csproj in Directory.EnumerateFiles(
                     Path.Combine(repoRoot, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var project = Path.GetFileNameWithoutExtension(csproj);
            var references = XDocument.Load(csproj)
                .Descendants("ProjectReference")
                .Select(e => Path.GetFileNameWithoutExtension(
                    (e.Attribute("Include")?.Value ?? string.Empty).Replace('\\', '/')))
                .Where(name => name.Length > 0)
                .ToList();
            graph[project] = references;
        }

        return graph;
    }

    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "adpilot.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
               ?? throw new InvalidOperationException("adpilot.sln not found above the test output directory.");
    }
}
