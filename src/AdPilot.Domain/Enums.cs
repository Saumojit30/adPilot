namespace AdPilot.Domain;

// Enumerations are persisted as short strings with check constraints
// (data-model.md "Indexes and constraints"), never as integers, so the
// database stays readable and rejects invalid values.

/// <summary>Anomaly-detection sensitivity per organization (FR-5.4).</summary>
public enum Sensitivity
{
    Low,
    Medium,
    High,
}

/// <summary>Role inside one organization (PRD section 3).</summary>
public enum Role
{
    Owner,
    Admin,
    Analyst,
    Viewer,
}

/// <summary>Ad platform channel (FR-2.x).</summary>
public enum Channel
{
    Google,
    Meta,
    Amazon,
}

/// <summary>Connection state of an ad account (FR-2.4).</summary>
public enum AdAccountStatus
{
    Connected,
    Disconnected,
    Error,
}

/// <summary>Sync run state (FR-3.5).</summary>
public enum SyncRunStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>Campaign state as reported by the channel.</summary>
public enum CampaignStatus
{
    Active,
    Paused,
    Archived,
}

/// <summary>Metric an anomaly was detected on (FR-5.1).</summary>
public enum MetricName
{
    Spend,
    Impressions,
    Clicks,
    Conversions,
    ConversionValue,
    Ctr,
    Cpc,
    Cpa,
    Roas,
}

/// <summary>Anomaly severity band (FR-5.2).</summary>
public enum Severity
{
    Low,
    Medium,
    High,
}

/// <summary>Anomaly lifecycle (FR-5.3); Dismissed is a false-positive label.</summary>
public enum AnomalyStatus
{
    Open,
    Acknowledged,
    Snoozed,
    Dismissed,
}

/// <summary>Budget recommendation decision state (FR-7.3).</summary>
public enum RecommendationStatus
{
    Pending,
    Accepted,
    Rejected,
}

/// <summary>Async report generation state (FR-6.3, ADR-006).</summary>
public enum ReportStatus
{
    Queued,
    Running,
    Completed,
    Failed,
}

/// <summary>Saved budget-simulation scenario decision state (T16, FR-7.3).</summary>
public enum BudgetSimulationScenarioStatus
{
    Saved,
    Accepted,
    Rejected,
}

/// <summary>How a saved scenario's allocations were produced (T16).</summary>
public enum BudgetSimulationMode
{
    Custom,
    Optimize,
}
