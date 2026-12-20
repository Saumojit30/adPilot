using AdPilot.Application.AdAccounts;
using AdPilot.Infrastructure.AdAccounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// Persistence registration + opt-in startup migration (T1).
/// Two connection strings (data-model.md "Rules for the database login"):
/// ConnectionStrings:SqlServer is the app login (DML only, RLS applies);
/// ConnectionStrings:SqlServerMigrator is the owner login used only to
/// apply migrations. Registering the context never opens a connection, so
/// hosts still start with the database absent (T0 health behaviour).
/// </summary>
public static class PersistenceServiceCollectionExtensions
{
    public const string AppConnectionStringName = "SqlServer";
    public const string MigratorConnectionStringName = "SqlServerMigrator";
    public const string ApplyMigrationsConfigKey = "Database:ApplyMigrationsOnStartup";

    public static IServiceCollection AddAdPilotPersistence(
        this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(AppConnectionStringName);
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(
                string.IsNullOrWhiteSpace(connectionString)
                    ? "Server=localhost,1433;Database=AdPilot;"
                    : connectionString));
        // T3: raw-SQL door (no production caller yet) + sample store.
        // ITenantContext must be registered by the host composition
        // (AddAdPilotTenancy via AddAdPilotApplication / Worker).
        services.AddScoped<TenantScopedSql>();
        services.AddScoped<IAdAccountStore, EfAdAccountStore>();
        return services;
    }

    /// <summary>
    /// Applies migrations with the migrator connection string, but only when
    /// explicitly enabled (Database:ApplyMigrationsOnStartup=true) and a
    /// migrator connection string is configured. Failure is logged, never
    /// fatal: readiness health checks report the missing database instead
    /// of the process crash-looping.
    /// </summary>
    public static async Task ApplyMigrationsIfEnabledAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!bool.TryParse(configuration[ApplyMigrationsConfigKey], out var enabled)
            || !enabled)
        {
            return;
        }

        var migratorConnectionString =
            configuration.GetConnectionString(MigratorConnectionStringName);
        if (string.IsNullOrWhiteSpace(migratorConnectionString))
        {
            logger.LogWarning(
                "{Key} is true but ConnectionStrings:{Name} is not configured; skipping migrations.",
                ApplyMigrationsConfigKey,
                MigratorConnectionStringName);
            return;
        }

        try
        {
            var options = new DbContextOptionsBuilder<AdPilotDbContext>()
                .UseSqlServer(migratorConnectionString)
                .Options;
            await using var context = new AdPilotDbContext(options);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // 5 min: first boot under compose load (image builds,
            // SQL Server cold start) can exceed 2 min; a timeout
            // here leaves seed-on-startup facing a missing schema
            // (CI run 50667019942).
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await context.Database.MigrateAsync(timeout.Token);
            logger.LogInformation("Database migrations applied (migrator login).");
        }
        catch (Exception ex)
        {
            // No connection string in the log; readiness will show 503.
            logger.LogError(
                ex, "Applying database migrations failed; continuing startup.");
        }
    }
}
