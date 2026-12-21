using System.Reflection;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// EF Core context for the shared-schema multi-tenant database (ADR-002).
/// T3 adds the application barrier on top of T1's RLS: a model-derived
/// global query filter over every ITenantOwned entity (Membership dual
/// predicate, mirroring ADR-009), SaveChanges stamping/rejection, and
/// the session-context connection interceptor. The tenant comes only
/// from ITenantContext (validated claims / explicit scope), never from
/// client input. A context constructed without a tenant context
/// (design-time, migrator) has an empty one: tenant queries return
/// zero rows and tenant writes throw — fail-closed — and no
/// interceptor is registered, so migrator/health connections acquire
/// no tenant context (design §5).
/// </summary>
public sealed class AdPilotDbContext : DbContext
{
    private readonly ITenantContext _tenant;
    private readonly bool _hasTenantContext;

    public AdPilotDbContext(DbContextOptions<AdPilotDbContext> options)
        : this(options, null)
    {
    }

    public AdPilotDbContext(
        DbContextOptions<AdPilotDbContext> options, ITenantContext? tenant)
        : base(options)
    {
        _tenant = tenant ?? new AmbientTenantContext();
        _hasTenantContext = tenant is not null;
    }

    // Referenced by the query filters so EF parameterises the current
    // values per query instead of baking them into the cached model
    // (design §2; pinned by test).
    public Guid? CurrentOrganizationId => _tenant.OrganizationId;

    public Guid? CurrentUserId => _tenant.UserId;

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<InvitationTokenIndex> InvitationTokenIndexes => Set<InvitationTokenIndex>();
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
    public DbSet<BudgetSimulationScenario> BudgetSimulationScenarios =>
        Set<BudgetSimulationScenario>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // Only app contexts (tenant context supplied via DI) get the
        // interceptor; migrator/design-time contexts stay context-free.
        if (_hasTenantContext)
        {
            optionsBuilder.AddInterceptors(
                new SessionContextConnectionInterceptor(_tenant));
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Table names are the singular names from data-model.md, not DbSet plurals.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AdPilotDbContext).Assembly);
        ApplyTenantQueryFilters(modelBuilder);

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

    /// <summary>
    /// Global query filter by convention over the ITenantOwned /
    /// IBridgeTenantOwned markers — model-derived exactly like the RLS
    /// table list in TenantRlsSql, never a hand-maintained list, so a
    /// new tenant entity cannot gain one barrier and miss the other.
    /// </summary>
    private void ApplyTenantQueryFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            var clrType = entityType.ClrType;
            if (typeof(IBridgeTenantOwned).IsAssignableFrom(clrType))
            {
                InvokeFilter(nameof(ApplyBridgeFilter), modelBuilder, clrType);
            }
            else if (typeof(ITenantOwned).IsAssignableFrom(clrType))
            {
                InvokeFilter(nameof(ApplyTenantFilter), modelBuilder, clrType);
            }
        }
    }

    private void InvokeFilter(string method, ModelBuilder modelBuilder, Type clrType) =>
        typeof(AdPilotDbContext)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(clrType)
            .Invoke(this, [modelBuilder]);

    private void ApplyTenantFilter<T>(ModelBuilder modelBuilder)
        where T : class, ITenantOwned =>
        // No org context => comparison against NULL => zero rows.
        modelBuilder.Entity<T>()
            .HasQueryFilter(e => e.OrganizationId == CurrentOrganizationId);

    private void ApplyBridgeFilter<T>(ModelBuilder modelBuilder)
        where T : class, IBridgeTenantOwned =>
        // Mirror ADR-009 dual FILTER: org context OR user context.
        // The union is a barrier, not a query: "members of this org"
        // use cases must still write the explicit org predicate.
        modelBuilder.Entity<T>()
            .HasQueryFilter(e =>
                e.OrganizationId == CurrentOrganizationId
                || e.UserId == CurrentUserId);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceTenantWriteRules();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        EnforceTenantWriteRules();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Decision 4 (stamp-if-empty + reject-mismatch), before any SQL:
    /// Added stamps an empty OrganizationId from context, accepts a
    /// matching preset, throws on a different preset; any tenant write
    /// with no org context throws (Membership included — a user-only
    /// scope cannot write memberships, mirroring the org-only BLOCK
    /// predicate); Modified/Deleted throw on tenant mismatch, and
    /// changing OrganizationId (moving a row between tenants) always
    /// throws. Always-overwrite was rejected: it masks cross-tenant
    /// bugs instead of surfacing them.
    /// </summary>
    private void EnforceTenantWriteRules()
    {
        // Entries() itself auto-detects changes, so disable that first:
        // detection must happen under our control (see below).
        var autoDetect = ChangeTracker.AutoDetectChangesEnabled;
        ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            EnforceTenantWriteRulesCore();
        }
        finally
        {
            ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    private void EnforceTenantWriteRulesCore()
    {
        // Move check first, before DetectChanges: OrganizationId is part
        // of the (OrganizationId, Id) alternate key, so EF's own change
        // detection would throw a generic key-modification error before
        // the tenant rule could name the real problem.
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.Entity is ITenantOwned owned
                && entry.State is EntityState.Unchanged or EntityState.Modified
                    or EntityState.Deleted
                && (Guid)entry.Property(nameof(ITenantOwned.OrganizationId))
                    .OriginalValue! != owned.OrganizationId)
            {
                throw new TenantMismatchException(
                    $"Cannot move {entry.Entity.GetType().Name} between tenants: " +
                    "rows do not move tenants.");
            }
        }

        try
        {
            ChangeTracker.DetectChanges();
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains("OrganizationId", StringComparison.Ordinal))
        {
            // Key properties carry no original-value snapshot, so a
            // tenant move surfaces here as EF's key-modification error;
            // translate it to the tenant rule it actually broke.
            throw new TenantMismatchException(
                "Cannot move a row between tenants: rows do not move tenants.");
        }

        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.Entity is not ITenantOwned tenantOwned
                || entry.State is not (EntityState.Added
                    or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            var organizationId = entry.Property(nameof(ITenantOwned.OrganizationId));
            var contextOrganizationId = _tenant.OrganizationId;

            if (entry.State == EntityState.Added)
            {
                if (tenantOwned.OrganizationId == Guid.Empty)
                {
                    organizationId.CurrentValue =
                        contextOrganizationId
                        ?? throw new TenantContextMissingException();
                }
                else if (contextOrganizationId is null)
                {
                    throw new TenantContextMissingException();
                }
                else if (tenantOwned.OrganizationId != contextOrganizationId.Value)
                {
                    throw new TenantMismatchException(
                        $"Cannot insert {entry.Entity.GetType().Name} for organization " +
                        $"{tenantOwned.OrganizationId} under tenant context " +
                        $"{contextOrganizationId.Value}.");
                }

                continue;
            }

            // Modified / Deleted.
            if (contextOrganizationId is null)
            {
                throw new TenantContextMissingException();
            }

            var original = (Guid)organizationId.OriginalValue!;
            if (original != tenantOwned.OrganizationId)
            {
                throw new TenantMismatchException(
                    $"Cannot move {entry.Entity.GetType().Name} from organization " +
                    $"{original} to {tenantOwned.OrganizationId}: rows do not move tenants.");
            }

            if (tenantOwned.OrganizationId != contextOrganizationId.Value)
            {
                throw new TenantMismatchException(
                    $"Cannot {entry.State.ToString().ToLowerInvariant()} " +
                    $"{entry.Entity.GetType().Name} of organization " +
                    $"{tenantOwned.OrganizationId} under tenant context " +
                    $"{contextOrganizationId.Value}.");
            }
        }
    }
}
