<!-- Exported faithfully from AdPilotEngineeringPack.docx (2026-12-20), api-contract tab. Requirement IDs preserved. -->

# API contract

## Conventions

The contract is REST over JSON; the machine-readable version is generated as openapi.yaml from the code and compared against this tab in review.

| Topic | Rule |
| --- | --- |
| Base path | /api/v1; breaking changes get /api/v2 |
| Authentication | Authorization: Bearer access token on everything except /auth/register, /auth/login, /auth/refresh and /health |
| Tenant | Never in the path, query or body. It comes from the token; POST /auth/switch-organization (body: organizationId + refreshToken, the single allow-listed tenant-naming request, re-validated against membership) returns a new token pair for another organization |
| Naming | JSON in camelCase; plural nouns; actions that are not CRUD are sub-resources such as /anomalies/{id}/dismiss |
| Dates | ISO 8601: yyyy-MM-dd for dates, UTC with Z for timestamps; from and to are inclusive; the range may not exceed 366 days |
| Money | Decimal string in the org reporting currency (top-level `currency` field), never a float; corrected in T7 to match the pinned overview example shape below |
| Pagination | page (from 1) and pageSize (default 25, maximum 100); response envelope has items, page, pageSize, total |
| Sorting and filters | sort=field or sort=-field; filters are plain query parameters such as channel=meta |
| Correlation | Client may send X-Correlation-Id; the API returns it on every response |
| Errors | application/problem+json with type, title, status, detail, code, correlationId, and errors for field problems |
| Status codes | 200, 201 with Location, 202 for queued work, 204, 400 validation, 401 unauthenticated, 403 forbidden or wrong tenant, 404 not found in this tenant, 409 conflict, 429 rate limited |
| Not found versus forbidden | A resource that belongs to another tenant returns 404, never 403, so existence is not revealed |

Roles. In the catalogue, V = Viewer, A = Analyst, D = Admin, O = Owner; a role includes every role to its left, so A means Analyst and above.

## Endpoint catalogue

Identity and organizations (M1)

| Method and path | Role | Purpose | PRD |
| --- | --- | --- | --- |
| POST /auth/register | Public | Create a user | FR-1.1 |
| POST /auth/login | Public | Return access and refresh tokens | FR-1.1 |
| POST /auth/refresh | Public | Rotate the refresh token, return new tokens | FR-1.1 |
| POST /auth/logout | V | Revoke the current refresh token | FR-1.1 |
| POST /auth/switch-organization | V | Return a token for another organization the user belongs to | FR-1.4 |
| GET /me | V | Current user, active organization, role, all memberships | FR-1.4 |
| POST /organizations | Authenticated | Create an organization; caller becomes Owner | FR-1.2 |
| GET /organizations/current | V | Active organization settings | FR-1.2 |
| PATCH /organizations/current | D | Change name, reporting currency, anomaly sensitivity | FR-5.4 |
| GET /organizations/current/members | D | List members | FR-1.3 |
| POST /organizations/current/invitations | D | Invite by email with a role | FR-1.3 |
| GET /organizations/current/invitations | D | List pending invitations (T4 addition) | FR-1.3 |
| POST /organizations/current/invitations/{id}/resend | D | Resend invitation, rotating the token (T4 addition) | FR-1.3 |
| DELETE /organizations/current/invitations/{id} | D | Revoke a pending invitation (T4 addition) | FR-1.3 |
| POST /invitations/{token}/accept | Authenticated | Join an organization | FR-1.3 |
| PATCH /organizations/current/members/{userId} | O | Change a member’s role | FR-1.3 |
| DELETE /organizations/current/members/{userId} | O | Remove a member | FR-1.3 |
| GET /audit-logs | D | Filterable audit trail | FR-1.6 |

Ad accounts and sync (M2, M3)

| Method and path | Role | Purpose | PRD |
| --- | --- | --- | --- |
| GET /ad-accounts | V | List accounts with connection health | FR-2.4 |
| POST /ad-accounts | D | Connect an account (channel, external id, credential) | FR-2.1 |
| DELETE /ad-accounts/{id} | D | Disconnect (wipes stored credential); data is kept unless purge=true | FR-2.1 |
| POST /ad-accounts/{id}/sync | D | Queue a sync or backfill for from and to; returns 202 | FR-3.1 |
| GET /ad-accounts/{id}/sync-runs | D | Recent runs with status and errors | FR-3.5 |

Connect semantics (T5): `POST /ad-accounts` body is
`{channel, externalAccountId, credential, displayName?}`; the
credential is validated through connector discovery, stored only as
AES-256-GCM ciphertext bound to the account row, and never returned.
Connecting an already-Connected account returns 409
`adaccount.already_connected`; POSTing a Disconnected account is the
reconnect/credential-rotation path (201, same account id). A bad
platform credential returns 400 `adaccount.credential_rejected`;
disconnecting an already-disconnected account returns 409
`adaccount.already_disconnected` (purge of a disconnected account is
allowed). `lastSyncUtc` stays null until the first successful T6 sync.

Sync semantics (T6): `POST /ad-accounts/{id}/sync` (Admin+,
`adaccounts.sync`) queues a run and returns 202 with the SyncRun;
queueing while a run is Queued/Running returns that same run
(idempotent). Body `{from?, to?}` inclusive, both or neither,
≤366 days; neither resolves to a 60-day first backfill ending
yesterday or an incremental window with 3-day overlap. A
Disconnected account returns 409 `adaccount.not_connected`;
cross-tenant ids return the identical 404. `GET
/ad-accounts/{id}/sync-runs` (Admin+) lists runs newest first in
the paged envelope. The Worker executes queued runs and schedules
daily syncs (1-minute due-check tick, due after 24h, Error accounts skipped);
`lastSyncUtc` means last *success* and `lastError` carries the
latest failure (FR-2.4).

Analytics (M4)

| Method and path | Role | Purpose | PRD |
| --- | --- | --- | --- |
| GET /analytics/overview | V | Totals and change versus the previous period; params from, to | FR-4.1 |
| GET /analytics/trend | V | Daily series; params from, to, metric, groupBy=none or channel | FR-4.2 |
| GET /analytics/channels | V | One row per channel with the same totals | FR-4.3 |
| GET /analytics/campaigns | V | Paged campaign table; filters channel, status, search; sort | FR-4.3 |
| GET /analytics/campaigns/{id}/daily | V | Daily metrics for one campaign | FR-4.4 |
| GET /analytics/export | V | CSV of the current table view | FR-4.5 |

Analytics semantics (T7): all five endpoints require
`analytics.read` (Viewer+); tenant comes only from the token
(no-org token → 403 `tenant.forbidden`; another tenant's campaign
id → identical 404). `from`/`to` inclusive, both or neither
(neither = last 30 days ending yesterday UTC), range ≤366 days;
unknown metric/groupBy/sort/channel/status values are 400, never
silently defaulted. Spend/revenue are reporting-currency sums
(Σ original × per-row stamped FxRate); ratios (ctrPct/cvrPct are
percent values) are derived from summed values at read time and
are `null` when the denominator is zero — never a fake 0.
Overview `changePct` compares the equal-length previous period
and is null when the previous value is 0 or undefined. Trend and
campaign-daily zero-fill every date in range with a `hasData`
flag distinguishing no-rows from rows summing to zero; channel
trend values sum to the ungrouped total per day. Campaign table
sorts by whitelist (`-field` descends, default `-spend`), null
ratios last in both directions, campaign-id tie-break. Overview
carries `lastSyncUtc`/`isStale` (>36h, NFR-7)/`asOfUtc`, computed
per request outside the Redis aggregate cache (org+generation
keyed, invalidated on sync success and account
connect/disconnect/purge, 15-minute TTL backstop, fail-open to
the database when Redis is down). CSV export (FR-4.5, priority C)
is deferred to land with/after the T9 table view — a recorded
decision, not an oversight.

Anomalies (M5) — implemented in T10 (`anomalies.read` Viewer+,
`anomalies.write` Analyst+). List is paged (page/pageSize ≤100),
filters status/severity/from/to (both-or-neither, ≤366d) and
campaignId, sorted metricDate desc then severity desc; expired
snoozes read as Open. Acknowledge/snooze/dismiss are idempotent
on repeat; acknowledge/snooze of a dismissed alert is 409
`anomaly.already_dismissed`; snooze body `{ snoozeUntilUtc }`
must be future and ≤90 days. Observed/expected/score are decimal
strings; metric/channel are lowercase strings.

| Method and path | Role | Purpose | PRD |
| --- | --- | --- | --- |
| GET /anomalies | V | Paged list; filters status, severity, from, to | FR-5.2 |
| POST /anomalies/{id}/acknowledge | A | Mark as seen | FR-5.3 |
| POST /anomalies/{id}/snooze | A | Hide until a given date | FR-5.3 |
| POST /anomalies/{id}/dismiss | A | Mark as a false positive | FR-5.3 |

Reports (M6) and budgets (M7)

| Method and path | Role | Purpose | PRD |
| --- | --- | --- | --- |
| POST /reports | A | Queue a report from prompt, from, to; returns 202 and the report id | FR-6.3 |
| GET /reports | V | History | FR-6.5 |
| GET /reports/{id} | V | Status and content; poll until Completed or Failed | FR-6.3 |
| GET /reports/{id}/tool-calls | A | The tool-call log behind the citations | FR-6.4 |
| GET /reports/{id}/export | V | format=md or pdf | FR-6.5 |
| GET and PUT /budgets/current | D | Total budget and per-channel limits (planned; not built) | FR-7.1 |
| GET /simulations/baseline?days=30\|60\|90 | V | Fitted channel curves summary, current daily averages, bounds, confidence, warnings (T16) | FR-7.2 |
| POST /simulations/project | V | Custom allocations or bounded optimal split at a fixed total; projected revenue/conversions/ROAS, impact range, marginal ROAS, confidence, reasons, warnings; `delta` compares projected against `modelBaseline` (curve at current allocation, same model both sides), while `baseline` stays actual historical averages; decimal-string money, cent-exact sum (T16) | FR-7.2 |
| POST /simulations/scenarios | A | Save scenario snapshot (server-recomputed); audited (T16) | FR-7.3 |
| GET /simulations/scenarios | V | Paged scenario history, optional status filter (T16) | FR-7.3 |
| GET /simulations/scenarios/{id} | V | Scenario detail with immutable snapshot (T16) | FR-7.3 |
| POST /simulations/scenarios/{id}/accept or reject | A | Record the decision; nothing is applied automatically; audited (T16) | FR-7.3 |
| GET /recommendations | V | Pending and decided | FR-7.2 |
| POST /recommendations/{id}/accept or reject | A | Record the decision; nothing is applied automatically | FR-7.3 |

Operations

| Method and path | Role | Purpose |
| --- | --- | --- |
| GET /health/live | Public | Process is up |
| GET /health/ready | Public | SQL Server and Redis reachable |

## Request and response examples

These examples fix field names and shapes, so frontend and backend can be built independently. Values are illustrative.

POST /auth/login

// request
{ "email": "priya@example.com", "password": "Str0ng!pass" }

// 200 response
{
  "accessToken": "eyJ...",
  "refreshToken": "r_9f2c...",
  "expiresInSeconds": 900,
  "user": { "id": "b1f5...", "email": "priya@example.com", "displayName": "Priya" },
  "activeOrganization": { "id": "3c9a...", "name": "Acme Retail", "role": "Analyst" },
  "memberships": [ { "organizationId": "3c9a...", "name": "Acme Retail", "role": "Analyst" } ],
  "permissions": [ "adaccounts.read", "organizations.current.read", "analytics.read" ]
}

// T8 (additive): AuthResponse, CreateOrganizationResponse and GET /me
// also carry "permissions" — the server role->permission map resolved
// for the active organization (empty with no active org). The web UI
// renders navigation from it; hiding is UX only, policies enforce.

GET /analytics/overview?from=2026-12-01&to=2026-12-07

{
  "range": { "from": "2026-12-01", "to": "2026-12-07" },
  "previousRange": { "from": "2026-11-24", "to": "2026-11-30" },
  "currency": "INR",
  "asOfUtc": "2026-12-08T02:10:00Z",
  "totals": {
    "spend":       { "value": "412350.00", "previous": "380100.00", "changePct": 8.49 },
    "conversions": { "value": "1284",      "previous": "1310",      "changePct": -1.98 },
    "roas":        { "value": "3.42",      "previous": "3.71",      "changePct": -7.82 },
    "cpa":         { "value": "321.14",    "previous": "290.15",    "changePct": 10.68 }
  },
  "byChannel": [
    { "channel": "google", "spend": "220000.00", "conversions": "700", "roas": "3.9", "cpa": "314.29" },
    { "channel": "meta",   "spend": "192350.00", "conversions": "584", "roas": "2.9", "cpa": "329.37" }
  ],
  "lastSyncUtc": "2026-12-08T01:45:00Z",
  "isStale": false
}

GET /anomalies?status=Open (one item)

{
  "id": "a7d1...",
  "campaignId": "c42e...",
  "campaignName": "Brand Search",
  "channel": "google",
  "metric": "spend",
  "metricDate": "2026-12-07",
  "observed": "18900.00",
  "expected": "6100.00",
  "severity": "High",
  "status": "Open",
  "explanation": "Spend was 3.1 times the 14-day median of 6,100.00 (robust score 7.4)."
}

POST /reports then GET /reports/{id}

// POST request
{ "prompt": "Summarize last week and tell me where to move budget", "from": "2026-12-01", "to": "2026-12-07" }

// 202 response
{ "id": "e5b0...", "status": "Queued" }

// GET when finished
{
  "id": "e5b0...", "status": "Completed",
  "contentMarkdown": "## Summary\nSpend rose 8.5% [tc:1] ...",
  "citations": [ { "toolCallId": "1", "toolName": "get_performance_summary" } ],
  "modelName": "configured-model-id", "promptVersion": "report-v1"
}

Error (any endpoint)

{
  "type": "https://adpilot.dev/problems/validation",
  "title": "Validation failed",
  "status": 400,
  "code": "validation.failed",
  "detail": "One or more fields are invalid.",
  "correlationId": "0f6b...",
  "errors": { "to": ["Date range may not exceed 366 days."] }
}
