# tenancy-rls Specification

## Purpose

The T1 schema and tenant-isolation design as built (`4103231`,
`94ee1e1`): all 17 data-model tables, composite tenant foreign keys,
model-generated row-level security over 14 protected tables including
Membership's dual predicate (ADR-009), and the two-login model.
Source: `docs/data-model.md`, `docs/architecture.md` ADR-002/ADR-009,
NFR-1, FR-3.3. **Runtime enforcement is CI-verified**:
GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20) — both jobs success, including the Testcontainers integration
step against real SQL Server and the compose-smoke job (stack up,
Api readiness reporting SQL Server + Redis healthy). The development
VM has no Docker, so locally verification remains build + unit/model
tests + offline-generated SQL inspection; exact CI test counts are
not readable (run logs need auth), so none are claimed here.

## Requirements

### Requirement: Full schema exists in the EF model and migration

The system SHALL define all 17 tables from `docs/data-model.md` in
an EF Core model and an InitialCreate migration, with enums as
strings under check constraints and the data model's column types
(money `decimal(18,4)`, currency `char(3)`, `date`/`datetime2`,
bigint identity metric key).

#### Scenario: Offline migration script contains the schema

- **WHEN** `dotnet ef migrations script --idempotent` is generated
  offline (committed at `deploy/sql/initial-create.sql`, 665 lines)
- **THEN** it contains all 17 tables, the named indexes
  (UX_Metric_Natural, IX_Metric_Org_Date with INCLUDEs,
  UX_Campaign_External, UX_AdAccount_External, UX_Membership,
  IX_Anomaly_Org_Status, IX_Report_Org_Created), enum and measure
  check constraints, and `has-pending-model-changes` reports none

#### Scenario: Migration applies to SQL Server in CI

- **WHEN** the migration is applied to an empty SQL Server database
  (Testcontainers suite and compose-smoke Api startup)
- **THEN** it applies cleanly — verified by GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20), both jobs success

### Requirement: Composite tenant foreign keys

Every tenant-owned table SHALL carry a non-null `OrganizationId`,
parent tables SHALL expose a unique key on `(OrganizationId, Id)`,
and child foreign keys SHALL be composite `(OrganizationId, parentId)`
so a row cannot reference another tenant's parent (NFR-1).

#### Scenario: Cross-tenant parent reference is rejected by the FK

- **WHEN** a DailyCampaignMetric row names a CampaignId belonging to
  a different organization
- **THEN** the composite foreign key rejects the insert (present in
  generated SQL; runtime covered by the CI Testcontainers suite,
  run 50643723645 success)

#### Scenario: Duplicate metric natural key is rejected

- **WHEN** a second metric is inserted for the same
  (OrganizationId, CampaignId, MetricDate)
- **THEN** UX_Metric_Natural rejects it, which is the idempotency key
  ingestion relies on (FR-3.3; runtime covered by the CI
  Testcontainers suite, run 50643723645 success)

### Requirement: Row-level security on every protected table, model-generated

The migration SHALL create the Security schema, predicate function(s)
and a security policy with FILTER and BLOCK (after insert, after
update) predicates for all 14 protected tables, with the table list
generated from the EF model (`ITenantOwned` = 13 org-only tables,
`IBridgeTenantOwned` = Membership) so a new tenant table cannot be
forgotten. The predicate reads the tenant from
`SESSION_CONTEXT(N'OrganizationId')`; with no session context, tenant
tables return zero rows.

#### Scenario: Generated SQL covers exactly the protected tables

- **WHEN** the offline script is inspected
- **THEN** it contains 14 FILTER and 28 BLOCK predicates across
  exactly the 14 protected tables (unit tests pin discovery counts
  and refuse an empty tenant-table list)

#### Scenario: Cross-tenant reads and writes are blocked at runtime

- **WHEN** the app login sets SESSION_CONTEXT to organization A and
  selects, inserts or updates rows belonging to organization B
- **THEN** selects return no B rows and writes fail — verified by
  the Testcontainers suite in GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20) (integration step success)

### Requirement: Membership dual-predicate RLS (ADR-009)

Membership SHALL be RLS-protected with a dual predicate (ADR-009):
FILTER allows `OrganizationId` = session org **OR** `UserId` =
session user; BLOCK (insert/update) requires the org context only.
Bootstrap writes SHALL set the org context server-side first.

#### Scenario: User context alone reads own memberships only

- **WHEN** only the UserId session context is set (login bootstrap)
- **THEN** the user sees exactly their own membership rows across
  organizations and no one else's (CI-verified, run 50643723645)

#### Scenario: User context alone cannot write memberships

- **WHEN** only the UserId context is set and a membership insert or
  role update is attempted (e.g. self-insert as Owner into another
  organization)
- **THEN** the BLOCK predicate rejects it (CI-verified, run
  50643723645)

#### Scenario: Neither context sees nothing

- **WHEN** neither OrganizationId nor UserId session context is set
- **THEN** Membership returns zero rows and writes are blocked

### Requirement: Two-login model with append-only audit log

The system SHALL define two SQL logins via
`deploy/sql/create-logins.sql`: `adpilot_migrator` (db_owner,
migrations only) and `adpilot_app` (DML only, not db_owner), with
AuditLog UPDATE/DELETE denied to the app login (FR-1.6).

#### Scenario: App login cannot tamper with the audit log

- **WHEN** the app login attempts to UPDATE or DELETE an AuditLog row
- **THEN** it fails, while INSERT succeeds (CI-verified,
  run 50643723645)

#### Scenario: Api starts without a database

- **WHEN** the Api starts with no SQL Server reachable
- **THEN** `/health/live` returns 200 and `/health/ready` returns 503
  naming the missing dependencies (verified locally in T0/T1)
