<!-- Exported faithfully from AdPilotEngineeringPack.docx (2026-12-20), data-model tab. Requirement IDs preserved. -->

# Data model

## Entity relationship diagram

The database is one shared schema: users sit outside the tenant boundary, everything else belongs to exactly one organization, and memberships are the one bridge case — they belong to both a user and an organization and get dual-predicate row-level security (ADR-009, see Row-level security below).

entity relationships · 13 core tables

Identity tables are on the top row; ingestion, advertising and intelligence tables sit inside the tenant boundary, with Membership on the boundary itself (dual-predicate RLS). DailyCampaignMetric is highlighted because it is the largest table and the one every dashboard and tool reads.

## Tables by area

Every table marked Tenant has a non-null OrganizationId column; ids are GUIDs except the high-volume metric table, which uses a bigint identity. Only additive measures are stored; CTR, CPC, CPA and ROAS are ratios and are computed at query time from summed values, because averaging stored ratios gives wrong totals.

Identity and access

| Table | Tenant | Key columns | Notes |
| --- | --- | --- | --- |
| Organization | Is the tenant | Id, Name, ReportingCurrency, Sensitivity, CreatedUtc | Sensitivity is Low, Medium or High |
| AppUser | No | Id, Email (unique), PasswordHash, DisplayName, CreatedUtc | A user can belong to many organizations |
| Membership | Bridge (dual-predicate RLS, ADR-009) | UserId, OrganizationId, Role | Unique on (UserId, OrganizationId); Role is Owner, Admin, Analyst or Viewer; reads allow org OR user context, writes org context only |
| Invitation | Yes | Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc, AcceptedUtc | Email delivery is stubbed in v1 |
| RefreshToken | No | Id, UserId, TokenHash, ExpiresUtc, RevokedUtc, ReplacedById | Rotation chain supports reuse detection |
| AuditLog | Yes | Id, OrganizationId, UserId, Action, Target, DetailJson, CorrelationId, CreatedUtc | Append only; no update or delete permission |

Connectivity and ingestion

| Table | Tenant | Key columns | Notes |
| --- | --- | --- | --- |
| AdAccount | Yes | Id, OrganizationId, Channel, ExternalAccountId, DisplayName, Currency, EncryptedCredential, Status, LastSyncUtc, LastError | Unique on (OrganizationId, Channel, ExternalAccountId); the credential is never selected into DTOs |
| SyncRun | Yes | Id, OrganizationId, AdAccountId, FromDate, ToDate, Status, StartedUtc, FinishedUtc, RowsUpserted, Error | Status is Running, Succeeded or Failed |
| RawIngestion | Yes | Id, OrganizationId, SyncRunId, PayloadJson, ReceivedUtc | Kept 30 days for replay |

Advertising data

| Table | Tenant | Key columns | Notes |
| --- | --- | --- | --- |
| Campaign | Yes | Id, OrganizationId, AdAccountId, Channel, ExternalCampaignId, Name, Status, DailyBudget | Unique on (OrganizationId, AdAccountId, ExternalCampaignId) |
| DailyCampaignMetric | Yes | Id (bigint), OrganizationId, CampaignId, MetricDate, Spend, Currency, FxRate, Impressions, Clicks, Conversions, ConversionValue, SyncRunId, LoadedUtc | Unique on (OrganizationId, CampaignId, MetricDate); this is the idempotency key |

Intelligence and reports

| Table | Tenant | Key columns | Notes |
| --- | --- | --- | --- |
| Anomaly | Yes | Id, OrganizationId, CampaignId, MetricName, MetricDate, Observed, Expected, Score, Severity, Status, Explanation, ResolvedBy, ResolvedUtc | Status is Open, Acknowledged, Snoozed or Dismissed; Dismissed counts as a false-positive label |
| BudgetPlan | Yes | Id, OrganizationId, PeriodStart, PeriodEnd, TotalBudget | One active plan per period |
| BudgetChannelLimit | Yes | PlanId, OrganizationId, Channel, MinAmount, MaxAmount | Optional per-channel limits |
| Recommendation | Yes | Id, OrganizationId, PlanId, FromChannel, ToChannel, Amount, ExpectedImpactLow, ExpectedImpactHigh, Reason, Status, DecidedBy, DecidedUtc | Status is Pending, Accepted or Rejected |
| Report | Yes | Id, OrganizationId, RequestedBy, Prompt, FromDate, ToDate, Status, ContentMarkdown, ModelName, PromptVersion, CreatedUtc, CompletedUtc | Status is Queued, Running, Completed or Failed |
| ReportToolCall | Yes | Id, OrganizationId, ReportId, ToolName, ArgumentsJson, ResultHash, RowCount, LatencyMs, CreatedUtc | Source for every citation in a report |

## Indexes and constraints

The unique key on the metric table does double duty: it prevents duplicates and it is the match condition for the upsert.

| Index | Columns | Purpose |
| --- | --- | --- |
| UX_Metric_Natural | (OrganizationId, CampaignId, MetricDate) unique | Idempotent loads (FR-3.3) |
| IX_Metric_Org_Date | (OrganizationId, MetricDate) include Spend, Clicks, Impressions, Conversions, ConversionValue | Dashboard aggregates without key lookups |
| UX_Campaign_External | (OrganizationId, AdAccountId, ExternalCampaignId) unique | Upsert campaigns by platform id |
| UX_AdAccount_External | (OrganizationId, Channel, ExternalAccountId) unique | Prevent connecting the same account twice |
| UX_Membership | (UserId, OrganizationId) unique | One role per user per organization |
| IX_Anomaly_Org_Status | (OrganizationId, Status, MetricDate desc) | Alert list |
| IX_Report_Org_Created | (OrganizationId, CreatedUtc desc) | Report history |

Rules

- Foreign keys always include the tenant: (OrganizationId, CampaignId) references the campaign’s own composite key, so a row cannot point at another tenant’s parent.

- Enumerations are stored as short strings with check constraints, so the database rejects invalid values.

- Impressions and Clicks cannot be negative; Clicks cannot exceed Impressions; Spend cannot be negative.

- Every parent table has a unique key on (OrganizationId, Id) so composite foreign keys are valid. The metric load is one MERGE per batch against the natural key, inside a transaction per SyncRun.

CREATE TABLE dbo.DailyCampaignMetric (
  Id              bigint IDENTITY(1,1) PRIMARY KEY,
  OrganizationId  uniqueidentifier NOT NULL,
  CampaignId      uniqueidentifier NOT NULL,
  MetricDate      date             NOT NULL,
  Spend           decimal(18,4)    NOT NULL CHECK (Spend >= 0),
  Currency        char(3)          NOT NULL,
  FxRate          decimal(18,8)    NOT NULL DEFAULT 1,
  Impressions     bigint           NOT NULL CHECK (Impressions >= 0),
  Clicks          bigint           NOT NULL CHECK (Clicks >= 0),
  Conversions     decimal(18,4)    NOT NULL CHECK (Conversions >= 0),
  ConversionValue decimal(18,4)    NOT NULL CHECK (ConversionValue >= 0),
  SyncRunId       uniqueidentifier NULL,
  LoadedUtc       datetime2        NOT NULL DEFAULT SYSUTCDATETIME(),
  CONSTRAINT CK_Metric_ClicksLeImpressions CHECK (Clicks <= Impressions),
  CONSTRAINT FK_Metric_Campaign FOREIGN KEY (OrganizationId, CampaignId)
    REFERENCES dbo.Campaign (OrganizationId, Id),
  CONSTRAINT UX_Metric_Natural UNIQUE (OrganizationId, CampaignId, MetricDate)
);

## Row-level security

The application sets the tenant once per connection; SQL Server then filters reads and blocks writes for any tenant table, even if a query forgets its WHERE clause. There are 14 protected tables: 13 org-only tables plus Membership, the bridge table, which uses a dual predicate (ADR-009).

CREATE SCHEMA Security;
GO
CREATE FUNCTION Security.fn_TenantPredicate(@OrganizationId uniqueidentifier)
RETURNS TABLE
WITH SCHEMABINDING
AS RETURN
  SELECT 1 AS Allowed
  WHERE @OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier);
GO
CREATE FUNCTION Security.fn_MembershipPredicate(
    @OrganizationId uniqueidentifier, @UserId uniqueidentifier)
RETURNS TABLE
WITH SCHEMABINDING
AS RETURN
  SELECT 1 AS Allowed
  WHERE @OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier)
     OR @UserId = TRY_CAST(SESSION_CONTEXT(N'UserId') AS uniqueidentifier);
GO
CREATE SECURITY POLICY Security.TenantPolicy
  ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.DailyCampaignMetric,
  ADD BLOCK  PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.DailyCampaignMetric AFTER INSERT,
  ADD BLOCK  PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.DailyCampaignMetric AFTER UPDATE,
  -- repeat the three lines above for every org-only tenant table (13 total)
  ADD FILTER PREDICATE Security.fn_MembershipPredicate(OrganizationId, UserId) ON dbo.Membership,
  ADD BLOCK  PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.Membership AFTER INSERT,
  ADD BLOCK  PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.Membership AFTER UPDATE
  WITH (STATE = ON);

Membership is dual-predicate because it is a bridge table (user + organization) and login has a chicken-and-egg: to mint a token carrying an organization, the system must first read the user's memberships, before any tenant context exists. So Membership reads (FILTER) allow the session OrganizationId context OR the session UserId context — login sets only UserId, after password verification, and the user sees exactly their own memberships across organizations; normal requests set both contexts and see the union. Membership writes (BLOCK insert/update) stay org-only: the UserId context alone must never permit a write, or a user could insert themselves into another organization as Owner. Bootstrap writes must therefore set the OrganizationId session context server-side before writing: organization creation (the app generates the new organization's GUID) and invitation accept (after invitation-token validation). With neither context set, Membership returns zero rows and writes are blocked, like every protected table.

How the tenant reaches SQL Server

- A connection interceptor runs sp_set_session_context with key OrganizationId and the value from ITenantContext, read-only, every time a connection opens. Authenticated requests also set key UserId (used only by Membership's dual filter predicate); the login bootstrap path sets UserId only, after password verification.

- Pooled connections are reset by the driver, so a value never leaks to the next request.

- Background jobs loop over organizations and set the context for each one before querying.

- A request with no tenant, such as login, uses a separate narrow code path that touches only non-tenant tables (AppUser, RefreshToken) plus Membership under the UserId session context (own memberships only, ADR-009).

Rules for the database login

- The API, Worker and MCP use a login that is not db_owner and cannot alter security policies; migrations use a separate login.

- AuditLog grants INSERT and SELECT only.

- A test connects as the application login, sets organization A, and proves that selecting, updating and inserting organization B rows returns nothing or fails. Membership tests additionally cover user-context-only reads (own memberships across orgs), the both-contexts union, neither-context zero rows, and user-context-only writes failing.

## Seed data and seeded anomalies

The mock connectors and the seeder share one deterministic generator, so every developer and every test sees the same numbers.

- Three organizations: Org A and Org B for isolation tests, and Org C with two users to test role differences.

- Two ad accounts per organization (for example Google and Meta; Amazon in Org A), 6 campaigns each, 60 days of history ending yesterday.

- Daily values follow a weekday pattern (weekends about 20% lower) plus small random noise from a fixed seed.

- Reporting currency INR for Org A, USD for Org B, to exercise conversion.

| Seeded anomaly | Org and campaign | Day | Expected detection |
| --- | --- | --- | --- |
| Spend spike of 3 times the normal level | Org A, Google brand search | Day 52 | High severity on Spend |
| CTR drop of 60% | Org A, Meta prospecting | Day 55 | Medium or High on CTR |
| Conversions fall to zero while spend continues | Org B, Amazon sponsored products | Day 57 | High on Conversions |
| Normal weekend dip | Every campaign | Every Saturday and Sunday | No alert |
| Small noise day (plus 10%) | Org C, any | Day 50 | No alert |

The detector is judged on this dataset: all three real anomalies found, neither normal pattern flagged.
