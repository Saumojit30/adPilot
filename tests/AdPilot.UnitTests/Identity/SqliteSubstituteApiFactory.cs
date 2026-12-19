using AdPilot.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.UnitTests.Identity;

/// <summary>
/// WebApplicationFactory host backed by EF Core SQLite in-memory
/// (T2 design §6, decision 2). SQLite is a SUBSTITUTE database: these
/// tests prove endpoint, token and lifecycle logic only. They prove
/// NOTHING about SQL Server row-level security, SESSION_CONTEXT, or
/// the ADR-009 bootstrap predicates — that verification is the CI
/// Testcontainers suite, labelled unverified locally.
/// </summary>
public sealed class SqliteSubstituteApiFactory : WebApplicationFactory<Program>
{
    public const string TestSigningKey =
        "test-only-signing-key-for-local-api-tests-0123456789abcdef";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public SqliteSubstituteApiFactory()
    {
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] = TestSigningKey,
                ["Auth:Issuer"] = "adpilot",
                ["Auth:Audience"] = "adpilot-api",
            });
        });
        builder.ConfigureServices(services =>
        {
            // Remove every EF registration for the context (including
            // provider configuration), else EF sees two providers.
            foreach (var descriptor in services
                         .Where(d => d.ServiceType == typeof(AdPilotDbContext) ||
                                     d.ServiceType == typeof(DbContextOptions) ||
                                     (d.ServiceType.IsGenericType &&
                                      d.ServiceType.GetGenericArguments()
                                          .Contains(typeof(AdPilotDbContext))))
                         .ToList())
            {
                services.Remove(descriptor);
            }
            services.AddDbContext<AdPilotDbContext>(options =>
                options.UseSqlite(_connection));
        });
    }

    /// <summary>Creates the substitute schema; call once per factory.</summary>
    public void EnsureDatabaseCreated()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Database.EnsureCreated();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _connection.Dispose();
        }
    }
}
