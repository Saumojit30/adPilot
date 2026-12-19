using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// Compose-file sanity (T0). Real SQL Server tests live in
/// RowLevelSecurityTests (T1) and need Docker/Testcontainers.
/// </summary>
public sealed class ComposeFileTests
{
    [Fact]
    public void Compose_file_declares_the_t0_services()
    {
        var root = FindRepoRoot();
        var compose = File.ReadAllText(Path.Combine(root, "deploy", "docker-compose.yml"));
        foreach (var service in new[] { "sqlserver:", "redis:", "api:", "worker:", "mcp:" })
        {
            Assert.Contains(service, compose);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "adpilot.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("adpilot.sln not found.");
    }
}
