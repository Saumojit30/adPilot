# mcp-server Specification

## Purpose
Read-only MCP server: four tenant-scoped tools behind a short-lived report-bound token, per-role tool filtering, audit per call, and rate limits (T12).

## Requirements

### Requirement: Report-token authentication (FR-6.2)

The MCP server SHALL accept only report tokens: HS256 JWT,
issuer `adpilot`, audience `mcp`, scope `read`, claims
`sub`, `org_id`, `role`, `report_id`, expiry 10 minutes
from mint. Any validation failure SHALL return 401 with no
query executed. The user access token (audience
`adpilot-api`) SHALL be rejected.

#### Scenario: Expired report token (SEC-5)

- **WHEN** a tool is called with an expired report token
- **THEN** the response is 401 and no store query runs

#### Scenario: Wrong audience (SEC-6)

- **WHEN** a tool is called with a user access token
- **THEN** the response is 401 and no store query runs

#### Scenario: Malformed claims

- **WHEN** a correctly signed token lacks `org_id`, carries
  an unparseable role, or omits `scope=read`
- **THEN** the response is 401 and no store query runs

### Requirement: Tenant from token only (FR-6.2, NFR-3)

Tenant, user, and role SHALL come only from the verified
token and SHALL establish the ambient tenant scope for the
call, so EF filtering and RLS apply. No tool schema SHALL
declare a tenant, organization, user, or role argument,
and unknown arguments SHALL be rejected, never ignored.

#### Scenario: Extra organization argument (SEC-1)

- **WHEN** any tool is called with an extra
  `organizationId` argument
- **THEN** the call is rejected as invalid arguments and
  nothing is queried

#### Scenario: Cross-tenant isolation (SEC-2)

- **WHEN** an Org A token calls a tool and Org B has data
  for the same dates
- **THEN** the result contains only Org A rows

### Requirement: Read-only tool catalogue (FR-6.1)

The server SHALL expose exactly four read-only tools —
`get_performance_summary`, `get_campaign_breakdown`,
`list_anomalies`, `get_budget_recommendations` — wrapping
the same services as the dashboard, with strict input
schemas, a 366-day date-range cap, and row caps. No write,
delete, or free-form SQL tool SHALL exist.

#### Scenario: Oversized date range (SEC-7)

- **WHEN** a tool is called with a 400-day date range
- **THEN** the call is rejected as invalid arguments

#### Scenario: Oversized limit (SEC-8)

- **WHEN** `get_campaign_breakdown` is called with
  `limit` 500
- **THEN** the call is rejected and never returns more
  than 50 rows

#### Scenario: Seeded summary parity

- **WHEN** a seeded Org A report token calls
  `get_performance_summary` for the seeded range
- **THEN** spend is non-zero and identical to the
  dashboard overview for the same range

### Requirement: Per-tool authorization

Tool listing SHALL be filtered by the token role's
permissions, and permission SHALL be re-checked on every
call. `get_budget_recommendations` SHALL require
`recommendations.read` (Analyst+); the other tools require
`analytics.read` / `anomalies.read` (Viewer+). Denied
calls SHALL be audited.

#### Scenario: Viewer tool list (SEC-3)

- **WHEN** a Viewer token lists tools
- **THEN** `get_budget_recommendations` is absent

#### Scenario: Viewer direct call (SEC-4)

- **WHEN** a Viewer token calls
  `get_budget_recommendations` directly
- **THEN** the call is denied and written to the audit log

### Requirement: Bounded, sanitized, decimal-string output

Every successful call SHALL return the common envelope
(`toolCallId`, `asOfUtc`, `currency`, `range`, `rowCount`,
`truncated`, `data`). Money and ratios SHALL be decimal
strings verbatim from the services, undefined ratios
`null`. Strings originating in tenant data SHALL have
control characters stripped and be length-capped. No
credential, token, or user-identity field SHALL appear in
any output.

#### Scenario: Instruction-bearing campaign name

- **WHEN** a campaign name contains control characters and
  instruction-like text
- **THEN** the returned name is sanitized and capped, as
  data in a structured field

#### Scenario: Truncation is explicit

- **WHEN** more campaigns match than the requested limit
- **THEN** `rowCount` equals the limit and `truncated` is
  true

### Requirement: Audit and rate limiting (FR-6.6)

Every authenticated call SHALL write one audit row with
tool, report id, sanitized arguments, row count, latency,
and outcome; result payloads and tokens SHALL never be
logged. Audit failure SHALL fail the call. Calls SHALL be
rate-limited per organization with a structured refusal.

#### Scenario: Successful call audited

- **WHEN** a tool call succeeds
- **THEN** an audit row exists with `report.tool_called`,
  the report id, row count, and latency

#### Scenario: Rate limit refusal

- **WHEN** an organization exceeds the per-minute call cap
- **THEN** the call is refused with `mcp.rate_limited` and
  audited as denied
