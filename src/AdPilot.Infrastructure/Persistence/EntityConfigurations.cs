using AdPilot.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AdPilot.Infrastructure.Persistence;

// EF configurations for every table in data-model.md (T1, NFR-1, FR-3.3).
// Rules encoded here:
//  - foreign keys between tenant tables are composite (OrganizationId, parentId)
//    referencing the parent's (OrganizationId, Id) alternate key, so a row
//    cannot point at another tenant's parent;
//  - enums persist as strings with check constraints;
//  - money decimal(18,4), FxRate decimal(18,8), currency char(3),
//    dates as date, timestamps datetime2 (UTC by convention).

internal static class ConfigurationHelpers
{
    /// <summary>Enum stored as its name, length-capped to the longest name.</summary>
    public static PropertyBuilder<TEnum> EnumAsString<TEnum>(
        this PropertyBuilder<TEnum> property) where TEnum : struct, Enum
    {
        return property
            .HasConversion<string>()
            .HasMaxLength(Enum.GetNames<TEnum>().Max(name => name.Length));
    }

    /// <summary>Check constraint restricting a column to the enum's names.</summary>
    public static string EnumCheckSql<TEnum>(string column) where TEnum : struct, Enum
    {
        var values = string.Join(", ", Enum.GetNames<TEnum>().Select(name => $"'{name}'"));
        return $"[{column}] IN ({values})";
    }

    public static PropertyBuilder<string> Currency(this PropertyBuilder<string> property)
    {
        return property.HasColumnType("char(3)").IsFixedLength().HasMaxLength(3);
    }

    public static PropertyBuilder<decimal> Money(this PropertyBuilder<decimal> property)
    {
        return property.HasColumnType("decimal(18,4)");
    }

    public static PropertyBuilder<decimal?> Money(this PropertyBuilder<decimal?> property)
    {
        return property.HasColumnType("decimal(18,4)");
    }
}

public sealed class OrganizationConfiguration : IEntityTypeConfiguration<Organization>
{
    public void Configure(EntityTypeBuilder<Organization> builder)
    {
        builder.ToTable("Organization", table => table.HasCheckConstraint(
            "CK_Organization_Sensitivity",
            ConfigurationHelpers.EnumCheckSql<Sensitivity>("Sensitivity")));
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.Name).HasMaxLength(200);
        builder.Property(e => e.ReportingCurrency).Currency();
        builder.Property(e => e.Sensitivity).EnumAsString();
        builder.Property(e => e.CreatedUtc).HasColumnType("datetime2");
    }
}

public sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> builder)
    {
        builder.ToTable("AppUser");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.Email).HasMaxLength(320);
        builder.HasIndex(e => e.Email).IsUnique().HasDatabaseName("UX_AppUser_Email");
        builder.Property(e => e.PasswordHash).HasMaxLength(512);
        builder.Property(e => e.DisplayName).HasMaxLength(200);
        builder.Property(e => e.CreatedUtc).HasColumnType("datetime2");
    }
}

public sealed class MembershipConfiguration : IEntityTypeConfiguration<Membership>
{
    public void Configure(EntityTypeBuilder<Membership> builder)
    {
        builder.ToTable("Membership", table => table.HasCheckConstraint(
            "CK_Membership_Role",
            ConfigurationHelpers.EnumCheckSql<Role>("Role")));
        builder.HasKey(e => new { e.UserId, e.OrganizationId });
        builder.Property(e => e.Role).EnumAsString();
        // data-model.md names this unique index explicitly (same columns as PK).
        builder.HasIndex(e => new { e.UserId, e.OrganizationId })
            .IsUnique()
            .HasDatabaseName("UX_Membership");
        builder.HasOne(e => e.User).WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class InvitationConfiguration : IEntityTypeConfiguration<Invitation>
{
    public void Configure(EntityTypeBuilder<Invitation> builder)
    {
        builder.ToTable("Invitation", table => table.HasCheckConstraint(
            "CK_Invitation_Role",
            ConfigurationHelpers.EnumCheckSql<Role>("Role")));
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_Invitation_OrganizationId_Id");
        builder.Property(e => e.Email).HasMaxLength(320);
        builder.Property(e => e.Role).EnumAsString();
        builder.Property(e => e.TokenHash).HasMaxLength(128);
        builder.Property(e => e.ExpiresUtc).HasColumnType("datetime2");
        builder.Property(e => e.AcceptedUtc).HasColumnType("datetime2");
        builder.Property(e => e.RevokedUtc).HasColumnType("datetime2");
        // T4: one pending invitation per (org, normalized email). The
        // filtered index is the race backstop behind the use-case check.
        builder.HasIndex(e => new { e.OrganizationId, e.Email })
            .IsUnique()
            .HasFilter("[AcceptedUtc] IS NULL AND [RevokedUtc] IS NULL")
            .HasDatabaseName("UX_Invitation_Pending");
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>
/// T4 design §7: non-tenant hash lookup for invitation accept. No RLS,
/// no email/role — hashes only. TokenHash is the primary key.
/// </summary>
public sealed class InvitationTokenIndexConfiguration
    : IEntityTypeConfiguration<InvitationTokenIndex>
{
    public void Configure(EntityTypeBuilder<InvitationTokenIndex> builder)
    {
        builder.ToTable("InvitationTokenIndex");
        builder.HasKey(e => e.TokenHash);
        builder.Property(e => e.TokenHash).HasMaxLength(128);
        builder.Property(e => e.ExpiresUtc).HasColumnType("datetime2");
        builder.HasIndex(e => e.InvitationId)
            .HasDatabaseName("IX_InvitationTokenIndex_InvitationId");
    }
}

public sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshToken");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.TokenHash).HasMaxLength(128);
        builder.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("UX_RefreshToken_TokenHash");
        builder.Property(e => e.ExpiresUtc).HasColumnType("datetime2");
        builder.Property(e => e.RevokedUtc).HasColumnType("datetime2");
        builder.HasOne(e => e.User).WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.ReplacedBy).WithMany()
            .HasForeignKey(e => e.ReplacedById)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("AuditLog");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_AuditLog_OrganizationId_Id");
        builder.Property(e => e.Action).HasMaxLength(100);
        builder.Property(e => e.Target).HasMaxLength(200);
        builder.Property(e => e.DetailJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.CorrelationId).HasMaxLength(64);
        builder.Property(e => e.CreatedUtc).HasColumnType("datetime2");
        builder.HasIndex(e => new { e.OrganizationId, e.CreatedUtc })
            .IsDescending(false, true)
            .HasDatabaseName("IX_AuditLog_Org_Created");
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.User).WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class AdAccountConfiguration : IEntityTypeConfiguration<AdAccount>
{
    public void Configure(EntityTypeBuilder<AdAccount> builder)
    {
        builder.ToTable("AdAccount", table =>
        {
            table.HasCheckConstraint(
                "CK_AdAccount_Channel",
                ConfigurationHelpers.EnumCheckSql<Channel>("Channel"));
            table.HasCheckConstraint(
                "CK_AdAccount_Status",
                ConfigurationHelpers.EnumCheckSql<AdAccountStatus>("Status"));
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_AdAccount_OrganizationId_Id");
        builder.Property(e => e.Channel).EnumAsString();
        builder.Property(e => e.ExternalAccountId).HasMaxLength(128);
        builder.Property(e => e.DisplayName).HasMaxLength(200);
        builder.Property(e => e.Currency).Currency();
        builder.Property(e => e.EncryptedCredential).HasColumnType("nvarchar(max)");
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.LastSyncUtc).HasColumnType("datetime2");
        builder.Property(e => e.LastError).HasMaxLength(1000);
        builder.HasIndex(e => new { e.OrganizationId, e.Channel, e.ExternalAccountId })
            .IsUnique()
            .HasDatabaseName("UX_AdAccount_External");
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SyncRunConfiguration : IEntityTypeConfiguration<SyncRun>
{
    public void Configure(EntityTypeBuilder<SyncRun> builder)
    {
        builder.ToTable("SyncRun", table =>
        {
            table.HasCheckConstraint(
                "CK_SyncRun_Status",
                ConfigurationHelpers.EnumCheckSql<SyncRunStatus>("Status"));
            table.HasCheckConstraint("CK_SyncRun_DateRange", "[ToDate] >= [FromDate]");
            table.HasCheckConstraint("CK_SyncRun_RowsUpserted", "[RowsUpserted] >= 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_SyncRun_OrganizationId_Id");
        builder.Property(e => e.FromDate).HasColumnType("date");
        builder.Property(e => e.ToDate).HasColumnType("date");
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.StartedUtc).HasColumnType("datetime2");
        builder.Property(e => e.FinishedUtc).HasColumnType("datetime2");
        builder.Property(e => e.Error).HasMaxLength(1000);
        // T6: one active (Queued/Running) run per account — the race
        // backstop behind idempotent queueing + conditional claim.
        builder.HasIndex(e => e.AdAccountId)
            .IsUnique()
            .HasFilter("[Status] IN ('Queued', 'Running')")
            .HasDatabaseName("UX_SyncRun_ActivePerAccount");
        builder.HasOne(e => e.AdAccount).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.AdAccountId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class RawIngestionConfiguration : IEntityTypeConfiguration<RawIngestion>
{
    public void Configure(EntityTypeBuilder<RawIngestion> builder)
    {
        builder.ToTable("RawIngestion");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_RawIngestion_OrganizationId_Id");
        builder.Property(e => e.PayloadJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.ReceivedUtc).HasColumnType("datetime2");
        builder.HasOne(e => e.SyncRun).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.SyncRunId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{
    public void Configure(EntityTypeBuilder<Campaign> builder)
    {
        builder.ToTable("Campaign", table =>
        {
            table.HasCheckConstraint(
                "CK_Campaign_Channel",
                ConfigurationHelpers.EnumCheckSql<Channel>("Channel"));
            table.HasCheckConstraint(
                "CK_Campaign_Status",
                ConfigurationHelpers.EnumCheckSql<CampaignStatus>("Status"));
            table.HasCheckConstraint(
                "CK_Campaign_DailyBudget", "[DailyBudget] IS NULL OR [DailyBudget] >= 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_Campaign_OrganizationId_Id");
        builder.Property(e => e.Channel).EnumAsString();
        builder.Property(e => e.ExternalCampaignId).HasMaxLength(128);
        builder.Property(e => e.Name).HasMaxLength(300);
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.DailyBudget).Money();
        builder.HasIndex(e => new { e.OrganizationId, e.AdAccountId, e.ExternalCampaignId })
            .IsUnique()
            .HasDatabaseName("UX_Campaign_External");
        builder.HasOne(e => e.AdAccount).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.AdAccountId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DailyCampaignMetricConfiguration
    : IEntityTypeConfiguration<DailyCampaignMetric>
{
    public void Configure(EntityTypeBuilder<DailyCampaignMetric> builder)
    {
        builder.ToTable("DailyCampaignMetric", table =>
        {
            table.HasCheckConstraint("CK_Metric_Spend", "[Spend] >= 0");
            table.HasCheckConstraint("CK_Metric_Impressions", "[Impressions] >= 0");
            table.HasCheckConstraint("CK_Metric_Clicks", "[Clicks] >= 0");
            table.HasCheckConstraint(
                "CK_Metric_ClicksLeImpressions", "[Clicks] <= [Impressions]");
            table.HasCheckConstraint("CK_Metric_Conversions", "[Conversions] >= 0");
            table.HasCheckConstraint(
                "CK_Metric_ConversionValue", "[ConversionValue] >= 0");
            table.HasCheckConstraint("CK_Metric_FxRate", "[FxRate] > 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedOnAdd();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_DailyCampaignMetric_OrganizationId_Id");
        builder.Property(e => e.MetricDate).HasColumnType("date");
        builder.Property(e => e.Spend).Money();
        builder.Property(e => e.Currency).Currency();
        builder.Property(e => e.FxRate)
            .HasColumnType("decimal(18,8)")
            .HasDefaultValue(1m);
        builder.Property(e => e.Conversions).Money();
        builder.Property(e => e.ConversionValue).Money();
        builder.Property(e => e.LoadedUtc)
            .HasColumnType("datetime2")
            .HasDefaultValueSql("SYSUTCDATETIME()");
        // Idempotency key (FR-3.3) and dashboard aggregate index (data-model.md).
        builder.HasIndex(e => new { e.OrganizationId, e.CampaignId, e.MetricDate })
            .IsUnique()
            .HasDatabaseName("UX_Metric_Natural");
        // T7: include FxRate + CampaignId so reporting-currency sums
        // and campaign grouping stay index-only (design §4).
        builder.HasIndex(e => new { e.OrganizationId, e.MetricDate })
            .IncludeProperties(e => new
            {
                e.Spend,
                e.Clicks,
                e.Impressions,
                e.Conversions,
                e.ConversionValue,
                e.FxRate,
                e.CampaignId,
            })
            .HasDatabaseName("IX_Metric_Org_Date");
        builder.HasOne(e => e.Campaign).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.CampaignId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.SyncRun).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.SyncRunId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class AnomalyConfiguration : IEntityTypeConfiguration<Anomaly>
{
    public void Configure(EntityTypeBuilder<Anomaly> builder)
    {
        builder.ToTable("Anomaly", table =>
        {
            table.HasCheckConstraint(
                "CK_Anomaly_MetricName",
                ConfigurationHelpers.EnumCheckSql<MetricName>("MetricName"));
            table.HasCheckConstraint(
                "CK_Anomaly_Severity",
                ConfigurationHelpers.EnumCheckSql<Severity>("Severity"));
            table.HasCheckConstraint(
                "CK_Anomaly_Status",
                ConfigurationHelpers.EnumCheckSql<AnomalyStatus>("Status"));
            table.HasCheckConstraint("CK_Anomaly_Score", "[Score] >= 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_Anomaly_OrganizationId_Id");
        builder.Property(e => e.MetricName).EnumAsString();
        builder.Property(e => e.MetricDate).HasColumnType("date");
        builder.Property(e => e.Observed).HasColumnType("decimal(18,4)");
        builder.Property(e => e.Expected).HasColumnType("decimal(18,4)");
        builder.Property(e => e.Score).HasColumnType("decimal(18,4)");
        builder.Property(e => e.Severity).EnumAsString();
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.Explanation).HasMaxLength(1000);
        builder.Property(e => e.ResolvedUtc).HasColumnType("datetime2");
        builder.Property(e => e.SnoozedUntilUtc).HasColumnType("datetime2");
        // T10 dedupe key (design §5): one alert per campaign metric-day.
        builder.HasIndex(e => new
            {
                e.OrganizationId, e.CampaignId, e.MetricName, e.MetricDate,
            })
            .IsUnique()
            .HasDatabaseName("UX_Anomaly_Dedupe");
        builder.HasIndex(e => new { e.OrganizationId, e.Status, e.MetricDate })
            .IsDescending(false, false, true)
            .HasDatabaseName("IX_Anomaly_Org_Status");
        builder.HasOne(e => e.Campaign).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.CampaignId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.Resolver).WithMany()
            .HasForeignKey(e => e.ResolvedBy)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class BudgetPlanConfiguration : IEntityTypeConfiguration<BudgetPlan>
{
    public void Configure(EntityTypeBuilder<BudgetPlan> builder)
    {
        builder.ToTable("BudgetPlan", table =>
        {
            table.HasCheckConstraint(
                "CK_BudgetPlan_Period", "[PeriodEnd] >= [PeriodStart]");
            table.HasCheckConstraint(
                "CK_BudgetPlan_TotalBudget", "[TotalBudget] >= 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_BudgetPlan_OrganizationId_Id");
        builder.Property(e => e.PeriodStart).HasColumnType("date");
        builder.Property(e => e.PeriodEnd).HasColumnType("date");
        builder.Property(e => e.TotalBudget).Money();
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class BudgetChannelLimitConfiguration
    : IEntityTypeConfiguration<BudgetChannelLimit>
{
    public void Configure(EntityTypeBuilder<BudgetChannelLimit> builder)
    {
        builder.ToTable("BudgetChannelLimit", table =>
        {
            table.HasCheckConstraint(
                "CK_BudgetChannelLimit_Channel",
                ConfigurationHelpers.EnumCheckSql<Channel>("Channel"));
            table.HasCheckConstraint(
                "CK_BudgetChannelLimit_MinAmount",
                "[MinAmount] IS NULL OR [MinAmount] >= 0");
            table.HasCheckConstraint(
                "CK_BudgetChannelLimit_MaxAmount",
                "[MaxAmount] IS NULL OR [MaxAmount] >= 0");
            table.HasCheckConstraint(
                "CK_BudgetChannelLimit_MinLeMax",
                "[MinAmount] IS NULL OR [MaxAmount] IS NULL OR [MinAmount] <= [MaxAmount]");
        });
        builder.HasKey(e => new { e.OrganizationId, e.PlanId, e.Channel });
        builder.Property(e => e.Channel).EnumAsString();
        builder.Property(e => e.MinAmount).Money();
        builder.Property(e => e.MaxAmount).Money();
        builder.HasOne(e => e.Plan).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.PlanId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class RecommendationConfiguration : IEntityTypeConfiguration<Recommendation>
{
    public void Configure(EntityTypeBuilder<Recommendation> builder)
    {
        builder.ToTable("Recommendation", table =>
        {
            table.HasCheckConstraint(
                "CK_Recommendation_FromChannel",
                ConfigurationHelpers.EnumCheckSql<Channel>("FromChannel"));
            table.HasCheckConstraint(
                "CK_Recommendation_ToChannel",
                ConfigurationHelpers.EnumCheckSql<Channel>("ToChannel"));
            table.HasCheckConstraint(
                "CK_Recommendation_Status",
                ConfigurationHelpers.EnumCheckSql<RecommendationStatus>("Status"));
            table.HasCheckConstraint("CK_Recommendation_Amount", "[Amount] >= 0");
            table.HasCheckConstraint(
                "CK_Recommendation_DifferentChannels", "[FromChannel] <> [ToChannel]");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_Recommendation_OrganizationId_Id");
        builder.Property(e => e.FromChannel).EnumAsString();
        builder.Property(e => e.ToChannel).EnumAsString();
        builder.Property(e => e.Amount).Money();
        builder.Property(e => e.ExpectedImpactLow).Money();
        builder.Property(e => e.ExpectedImpactHigh).Money();
        builder.Property(e => e.Reason).HasMaxLength(1000);
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.DecidedUtc).HasColumnType("datetime2");
        builder.HasOne(e => e.Plan).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.PlanId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.Decider).WithMany()
            .HasForeignKey(e => e.DecidedBy)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class ReportConfiguration : IEntityTypeConfiguration<Report>
{
    public void Configure(EntityTypeBuilder<Report> builder)
    {
        builder.ToTable("Report", table =>
        {
            table.HasCheckConstraint(
                "CK_Report_Status",
                ConfigurationHelpers.EnumCheckSql<ReportStatus>("Status"));
            table.HasCheckConstraint("CK_Report_DateRange", "[ToDate] >= [FromDate]");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_Report_OrganizationId_Id");
        builder.Property(e => e.Prompt).HasMaxLength(2000);
        builder.Property(e => e.FromDate).HasColumnType("date");
        builder.Property(e => e.ToDate).HasColumnType("date");
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.ContentMarkdown).HasColumnType("nvarchar(max)");
        builder.Property(e => e.ModelName).HasMaxLength(128);
        builder.Property(e => e.PromptVersion).HasMaxLength(64);
        // T14 queue/outcome columns (design §4).
        builder.Property(e => e.FailureReason).HasMaxLength(512);
        builder.Property(e => e.ViolationsJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.CitationsJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.Attempts).HasDefaultValue(0);
        builder.Property(e => e.CreatedUtc).HasColumnType("datetime2");
        builder.Property(e => e.StartedUtc).HasColumnType("datetime2");
        builder.Property(e => e.CompletedUtc).HasColumnType("datetime2");
        builder.HasIndex(e => new { e.OrganizationId, e.CreatedUtc })
            .IsDescending(false, true)
            .HasDatabaseName("IX_Report_Org_Created");
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.Requester).WithMany()
            .HasForeignKey(e => e.RequestedBy)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class ReportToolCallConfiguration : IEntityTypeConfiguration<ReportToolCall>
{
    public void Configure(EntityTypeBuilder<ReportToolCall> builder)
    {
        builder.ToTable("ReportToolCall", table =>
        {
            table.HasCheckConstraint(
                "CK_ReportToolCall_RowCount", "[RowCount] >= 0");
            table.HasCheckConstraint(
                "CK_ReportToolCall_LatencyMs", "[LatencyMs] >= 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_ReportToolCall_OrganizationId_Id");
        builder.Property(e => e.ToolName).HasMaxLength(100);
        builder.Property(e => e.ArgumentsJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.ResultHash).HasMaxLength(128);
        builder.Property(e => e.Outcome).HasMaxLength(32);
        builder.Property(e => e.CreatedUtc).HasColumnType("datetime2");
        // T14: citation sequence unique per report — a replayed or
        // retried persist cannot duplicate citation rows (design §4).
        builder.HasIndex(e => new { e.OrganizationId, e.ReportId, e.Sequence })
            .IsUnique()
            .HasDatabaseName("UX_ReportToolCall_Org_Report_Sequence");
        builder.HasOne(e => e.Report).WithMany()
            .HasForeignKey(e => new { e.OrganizationId, e.ReportId })
            .HasPrincipalKey(e => new { e.OrganizationId, e.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class BudgetSimulationScenarioConfiguration
    : IEntityTypeConfiguration<BudgetSimulationScenario>
{
    public void Configure(EntityTypeBuilder<BudgetSimulationScenario> builder)
    {
        builder.ToTable("BudgetSimulationScenario", table =>
        {
            table.HasCheckConstraint(
                "CK_BudgetSimulationScenario_Status",
                ConfigurationHelpers.EnumCheckSql<
                    BudgetSimulationScenarioStatus>("Status"));
            table.HasCheckConstraint(
                "CK_BudgetSimulationScenario_Mode",
                ConfigurationHelpers.EnumCheckSql<BudgetSimulationMode>("Mode"));
            table.HasCheckConstraint(
                "CK_BudgetSimulationScenario_WindowDays",
                "[WindowDays] IN (30, 60, 90)");
            table.HasCheckConstraint(
                "CK_BudgetSimulationScenario_TotalDailyBudget",
                "[TotalDailyBudget] > 0");
            table.HasCheckConstraint(
                "CK_BudgetSimulationScenario_DateRange",
                "[ToDate] >= [FromDate]");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasAlternateKey(e => new { e.OrganizationId, e.Id })
            .HasName("AK_BudgetSimulationScenario_OrganizationId_Id");
        builder.Property(e => e.Name).HasMaxLength(120);
        builder.Property(e => e.FromDate).HasColumnType("date");
        builder.Property(e => e.ToDate).HasColumnType("date");
        builder.Property(e => e.Currency).Currency();
        builder.Property(e => e.TotalDailyBudget).Money();
        builder.Property(e => e.Mode).EnumAsString();
        builder.Property(e => e.ModelVersion).HasMaxLength(32);
        builder.Property(e => e.AllocationsJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.BaselineJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.ProjectedJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.WarningsJson).HasColumnType("nvarchar(max)");
        builder.Property(e => e.Status).EnumAsString();
        builder.Property(e => e.DecidedUtc).HasColumnType("datetime2");
        builder.Property(e => e.CreatedUtc).HasColumnType("datetime2");
        builder.HasIndex(e => new { e.OrganizationId, e.CreatedUtc })
            .IsDescending(false, true)
            .HasDatabaseName("IX_BudgetSimulationScenario_Org_Created");
        builder.HasIndex(e => new { e.OrganizationId, e.Status })
            .HasDatabaseName("IX_BudgetSimulationScenario_Org_Status");
        builder.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.Creator).WithMany()
            .HasForeignKey(e => e.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction);
        builder.HasOne(e => e.Decider).WithMany()
            .HasForeignKey(e => e.DecidedBy)
            .OnDelete(DeleteBehavior.NoAction);
    }
}
