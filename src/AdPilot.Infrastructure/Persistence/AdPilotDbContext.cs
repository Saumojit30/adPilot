using AdPilot.Domain;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// EF Core context for the shared-schema multi-tenant database (ADR-002).
/// T1 owns schema + RLS only; the tenant query filter and SESSION_CONTEXT
/// interceptor arrive in T3, so nothing here reads a tenant yet.
/// </summary>
public sealed class AdPilotDbContext(DbContextOptions<AdPilotDbContext> options)
    : DbContext(options)
{
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<AdAccount> AdAccounts => Set<AdAccount>();
    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();
    public DbSet<RawIngestion> RawIngestions => Set<RawIngestion>();
    public DbSet<Campaign> Campaigns => Set<Campaign>();
    public DbSet<DailyCampaignMetric> DailyCampaignMetrics => Set<DailyCampaignMetric>();
    public DbSet<Anomaly> Anomalies => Set<Anomaly>();
    public DbSet<BudgetPlan> BudgetPlans => Set<BudgetPlan>();
    public DbSet<BudgetChannelLimit> BudgetChannelLimits => Set<BudgetChannelLimit>();
    public DbSet<Recommendation> Recommendations => Set<Recommendation>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<ReportToolCall> ReportToolCalls => Set<ReportToolCall>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Table names are the singular names from data-model.md, not DbSet plurals.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AdPilotDbContext).Assembly);

        if (Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) == true)
        {
            // Local API tests substitute SQLite for SQL Server (T2 design
            // §6): drop SQL Server column types / default SQL SQLite
            // cannot parse. This proves nothing about RLS — session
            // context and predicates do not exist in SQLite.
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    property.SetColumnType(null);
                    property.SetDefaultValueSql(null);
                }
            }
        }
    }
}
