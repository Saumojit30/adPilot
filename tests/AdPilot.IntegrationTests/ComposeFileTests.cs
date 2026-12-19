using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T0 integration scaffold. Real SQL Server/Redis integration tests need
/// Docker (Testcontainers) and arrive with the schema in T1; they run in CI
/// where Docker exists. Nothing here claims database verification.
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

    [Fact(Skip = "Requires Docker/Testcontainers and the T1 schema; runs in CI from T1 onward.")]
    public void SqlServer_row_level_security_isolates_tenants()
    {
        // Implemented in T1 (NFR-1): app login + SESSION_CONTEXT must hide other tenants' rows.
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
