using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// Design-time factory so `dotnet ef` works offline (migrations add/script
/// need no live database). The connection string is a placeholder for model
/// building only; real values come from configuration at runtime and from
/// ConnectionStrings__SqlServerMigrator when applying migrations.
/// </summary>
public sealed class AdPilotDbContextFactory : IDesignTimeDbContextFactory<AdPilotDbContext>
{
    public AdPilotDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__SqlServerMigrator")
            ?? "Server=localhost,1433;Database=AdPilot;TrustServerCertificate=True;Encrypt=False";
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        return new AdPilotDbContext(options);
    }
}
