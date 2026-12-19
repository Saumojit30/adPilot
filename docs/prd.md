<!-- Exported faithfully from AdPilotPRD.docx (2026-12-20). Requirement IDs preserved. -->

# AdPilot — Product Requirements Document

Dec 19, 2026 · @Jit

## 1. Product overview

AdPilot is a multi-tenant platform that unifies Google Ads, Meta Ads and Amazon Ads data into one place, then turns it into analytics, anomaly alerts, budget recommendations and AI-written reports.

Vision. An advertiser or agency opens one screen and answers three questions in under a minute: what happened, why it happened, and what to do next, across every channel.

Problem. Advertisers run spend across several ad platforms, each with its own metrics, naming, currency and reporting delay. Teams stitch exports together in spreadsheets, notice overspend or tracking breaks late, and move budget by gut feel. Agencies repeat this for every client.

Why this fits DeltaX. DeltaX sells an Advertising Cloud that optimizes spend across channels from one interface. AdPilot deliberately mirrors that domain and stack (C#, Python, Vue, SQL Server multi-tenancy, ELK, REST, BDD, CI/CD), so every design choice here doubles as interview material.

Product in one line. Connect accounts, normalize data, see unified performance, get alerted to anomalies, get budget moves with reasons, and ask for reports in plain language.

## 2. Goals, non-goals and success metrics

The goal is a credible, demo-able platform that shows unified analytics, one real intelligence feature and one MCP-secured AI report flow, with clean documentation behind each.

Goals

- G1. One normalized data model across Google, Meta and Amazon (spend, impressions, clicks, conversions, revenue).

- G2. Strict tenant isolation at every layer: API, database, cache, MCP tools.

- G3. Proactive intelligence: anomalies detected and budget moves recommended, each with a stated reason.

- G4. AI reports that are grounded in tenant data and never invent numbers.

- G5. Every module documented, small, independently testable and observable.

Non-goals (v1)

- Creating or editing campaigns on the ad platforms (read-only in v1).

- Automatic budget changes without human approval.

- Real-time bidding or sub-hour data freshness.

- Billing, invoicing and a public self-serve signup flow.

- Native mobile apps.

Success metrics

| Metric | Target | How measured |
| --- | --- | --- |
| Cross-tenant data leaks | 0 in automated tests | Authorization test suite on every API and MCP tool |
| Dashboard load (30-day, 3 channels) | p95 under 2 s | Load test with seeded data |
| Anomaly detection on injected spikes | At least 80% recall, under 20% false alerts | Synthetic dataset with labelled anomalies |
| AI report factual accuracy | 100% of figures traceable to a tool call | Output validator plus spot checks |
| Report generation time | Under 30 s for a 30-day report | Timed in staging |
| Code coverage on core services | At least 70% | CI report |

## 3. Personas and tenancy model

AdPilot has four personas and one tenancy rule: an organization is the tenant, and every row, cache key and tool call carries its OrganizationId.

| Persona | Context | Main need |
| --- | --- | --- |
| Priya, Performance Marketer | Runs daily spend across 3 channels for one brand | See what changed since yesterday and fix it fast |
| Arjun, Agency Account Manager | Manages 10+ client organizations | Switch clients quickly and send a clean weekly report |
| Meera, Marketing Head | Owns the budget, reviews weekly | Know where the next rupee should go, and why |
| Sam, Org Admin | Owns setup and access | Connect accounts, invite users, control who sees what |

Roles inside an organization

| Role | Can do |
| --- | --- |
| Owner | Everything, including deleting the organization and managing roles |
| Admin | Connect ad accounts, invite users, configure alerts and budgets |
| Analyst | View all data, run reports, acknowledge alerts, accept or reject recommendations |
| Viewer | View dashboards and saved reports only |

Tenancy rules

- A user can belong to several organizations with a different role in each (agency case).

- Every request resolves exactly one active organization from the token and the selected tenant, never from a client-supplied field alone.

- Ad-account credentials belong to one organization and are never shared.

## 4. Scope and phasing

The full vision is built in phases; Phase 0 and Phase 1 are what you document and prototype during placement prep, and everything after is designed on paper only.

| Module | Priority | Phase | Prototype depth |
| --- | --- | --- | --- |
| M1 Identity, organizations, RBAC | Must | 0 | Working: JWT login, org switch, roles |
| M2 Ad-account connectors (Google, Meta, Amazon) | Must | 0 | Mock connectors behind a real interface; no live API calls |
| M3 Ingestion and normalization pipeline | Must | 0 | Working: load mock data into the unified schema |
| M4 Campaign analytics dashboard | Must | 1 | Working: KPIs, trends, channel and campaign tables |
| M5 Anomaly detection | Should | 1 | Working: statistical detector plus alert list |
| M6 MCP reporting server and AI report generation | Should | 1 | Working: 3 to 4 secure tools, one report flow |
| M7 Budget optimization recommendations | Should | 2 | Rule-based first; documented design for model-based |
| M8 Alert delivery (email, webhook), scheduled reports | Could | 2 | Design only |
| M9 Observability (ELK) and audit trail | Should | 1 | Structured logs plus audit table; ELK in Docker if time allows |
| M10 Azure deployment, CI/CD | Could | 3 | Dockerfiles and a pipeline file; deploy only if time allows |
| Live OAuth with real ad platforms | Won’t (v1) | 3 | Documented flow only |

Why mock connectors first. Real Google, Meta and Amazon access needs developer tokens, app review and approved accounts, which can take weeks. A connector interface with a mock implementation proves the architecture and keeps demos reliable. Swapping in a real connector later is one class, not a redesign.

The 10-day slice. Documentation and architecture come first (PRD, schema, API contract, MCP design). Then one vertical slice: login, mock ingestion, dashboard, one anomaly rule, one MCP-backed report. Phase 2 and 3 stay on paper.

## 5. Functional requirements

Each requirement has a stable ID so tests, tasks and Antigravity prompts can reference it. Priority: M = Must, S = Should, C = Could.

### M1 Identity, organizations and access

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-1.1 | Users register and sign in with email and password; sessions use short-lived JWT access tokens plus refresh tokens | M |
| FR-1.2 | A user can create an organization and becomes its Owner | M |
| FR-1.3 | Owners and Admins invite users by email and assign a role | M |
| FR-1.4 | A user in several organizations can switch the active one; the token carries the active OrganizationId and role | M |
| FR-1.5 | Every API endpoint enforces role permissions server-side | M |
| FR-1.6 | Security-relevant actions (login, role change, account connect, tool call) are written to an audit log | S |

### M2 Ad-account connectors

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-2.1 | Admins connect an ad account per channel; the credential is stored encrypted and never returned by the API | M |
| FR-2.2 | Each channel implements one connector interface: list accounts, list campaigns, fetch daily metrics for a date range | M |
| FR-2.3 | A mock connector produces deterministic, realistic data including seeded anomalies | M |
| FR-2.4 | Connection health (last sync time, last error) is visible per account | S |
| FR-2.5 | A real OAuth flow for at least one channel | C |

### M3 Ingestion and normalization

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-3.1 | A scheduled job syncs each connected account daily and supports manual backfill of a date range | M |
| FR-3.2 | Channel-specific fields map to one unified schema: spend, impressions, clicks, conversions, conversion value, plus derived CTR, CPC, CPA, ROAS | M |
| FR-3.3 | Re-running a sync for the same account and date is idempotent (no duplicate rows) | M |
| FR-3.4 | Currencies are stored in original currency and converted to the organization’s reporting currency at a stored rate | S |
| FR-3.5 | A failed sync retries with backoff and records the failure without blocking other accounts | S |

### M4 Campaign analytics

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-4.1 | Overview page shows total spend, conversions, ROAS and CPA for a date range, with change versus the previous period | M |
| FR-4.2 | Trend chart by day, splittable by channel | M |
| FR-4.3 | Channel comparison table and sortable campaign table with filters (channel, status, date) | M |
| FR-4.4 | Drill-down from channel to campaign to daily metrics | S |
| FR-4.5 | CSV export of any table view | C |

### M5 Anomaly detection

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-5.1 | Daily job scores each campaign metric against its own recent baseline and flags large deviations | M |
| FR-5.2 | Each alert records metric, campaign, observed versus expected value, severity and a plain-language explanation | M |
| FR-5.3 | Users acknowledge, snooze or dismiss alerts; dismissals feed back as false-positive labels | S |
| FR-5.4 | Per-organization sensitivity setting (low, medium, high) | C |

### M6 MCP reporting and AI reports

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-6.1 | An MCP server exposes read-only tools: get_performance_summary, get_campaign_breakdown, list_anomalies, get_budget_recommendations | M |
| FR-6.2 | Every tool call is authenticated and authorized for one tenant; the tenant is taken from the verified token, never from the model’s arguments | M |
| FR-6.3 | Users request a report in natural language (for example, last week’s performance and what to change); the AI service plans tool calls and drafts the report | M |
| FR-6.4 | Every number in a report cites the tool call that produced it; unsupported figures are rejected by a validator | M |
| FR-6.5 | Reports are saved, versioned and exportable as PDF or Markdown | S |
| FR-6.6 | Tool calls are rate-limited per tenant and logged with arguments, row counts and latency | S |

### M7 Budget optimization

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-7.1 | Admins set a total budget and optional per-channel min and max for a period | S |
| FR-7.2 | The system recommends reallocations based on marginal ROAS and spend pacing, with an expected impact range and reasons | S |
| FR-7.3 | Recommendations are never applied automatically; users accept or reject, and the decision is stored | S |
| FR-7.4 | Pacing alerts when a channel is on track to over- or underspend | C |

### M9 Observability

| ID | Requirement | Pri |
| --- | --- | --- |
| FR-9.1 | All services emit structured JSON logs with TenantId, CorrelationId and service name | S |
| FR-9.2 | Logs ship to Elasticsearch through Logstash with a Kibana dashboard for errors, sync health and tool-call latency | C |

## 6. Non-functional requirements

Security and tenant isolation outrank every other quality attribute; when two requirements conflict, isolation wins.

| ID | Area | Requirement |
| --- | --- | --- |
| NFR-1 | Tenant isolation | Every tenant-owned table has OrganizationId; queries filter by it through one data-access layer, backed by SQL Server row-level security as a second barrier |
| NFR-2 | Security | Passwords hashed with a modern algorithm; secrets in Azure Key Vault (environment variables locally); OWASP top 10 reviewed; ad credentials encrypted at rest |
| NFR-3 | MCP safety | Read-only tools, allow-listed per role, typed arguments validated, row caps per call, no free-form SQL exposed to the model |
| NFR-4 | Performance | Dashboard p95 under 2 s for 90 days of data across 3 channels and 50 campaigns; cached aggregates in Redis with explicit invalidation after sync |
| NFR-5 | Scalability | Designed for 500 tenants and 5 million daily metric rows; ingestion workers scale horizontally |
| NFR-6 | Reliability | Idempotent jobs, retries with backoff, dead-letter list for failed syncs; ingestion failure never affects reads |
| NFR-7 | Data freshness | Daily sync by default; stale-data banner if the last sync is over 36 hours old |
| NFR-8 | Observability | Correlation ID flows from browser to API to AI service to MCP tool; structured logs searchable by tenant |
| NFR-9 | AI quality | Temperature low, tool-grounded answers only, validator checks numbers, prompts and model versions stored with each report |
| NFR-10 | Testability | Each module ships with unit tests and BDD scenarios (Given/When/Then) for its acceptance criteria; CI runs them on every push |
| NFR-11 | Maintainability | Clean layering (API, application, domain, infrastructure), REST conventions, OpenAPI contract, architecture decisions recorded as short ADRs |
| NFR-12 | Portability | Everything runs locally with one docker compose command; Azure is a deployment target, not a development dependency |
| NFR-13 | Privacy | No end-customer personal data is stored; only aggregated campaign metrics; tenant data deletable on request |

## 7. User stories and acceptance criteria

These cover the Must modules and the first Should features. Each criterion is written as Given/When/Then so it becomes a BDD scenario unchanged.

### US-1 Switch organization (FR-1.4)

As Arjun, I want to switch between client organizations so that I only see one client’s data at a time.

- Given I belong to Orgs A and B, when I select Org B, then every dashboard and API response shows only Org B data.

- Given I belong to Org A only, when I request data with Org B’s id, then I get 403 and the attempt is audited.

- Given my role is Viewer in Org B, when I open account settings, then connect and invite actions are hidden and the API rejects them.

### US-2 Connect an ad account (FR-2.1, FR-2.2)

As Sam, I want to connect a Google, Meta or Amazon account so that its data flows into AdPilot.

- Given I am an Admin, when I connect an account with valid mock credentials, then it appears as Connected with a last-sync time.

- Given any account exists, when I call any API, then the credential never appears in a response or log.

- Given I am an Analyst, when I try to connect an account, then I get 403.

### US-3 Trustworthy ingestion (FR-3.1 to FR-3.3)

As Priya, I want data synced daily and not duplicated so that my numbers match the platforms.

- Given an account with 30 days of mock data, when I run a backfill twice, then the row count equals 30 days times campaigns, not double.

- Given a Google row with cost in micros, when it is normalized, then spend equals cost divided by 1,000,000 in the unified schema.

- Given one account fails to sync, when the job ends, then other accounts are updated and the failure is visible in connection health.

### US-4 Unified overview (FR-4.1, FR-4.2)

As Meera, I want one overview of all channels so that I can judge performance in under a minute.

- Given 3 connected channels, when I open the overview for the last 7 days, then I see total spend, conversions, ROAS and CPA with the percent change versus the prior 7 days.

- Given I split the trend by channel, when the chart renders, then the channel values sum to the total for each day.

- Given the last sync is over 36 hours old, when I open the overview, then a stale-data banner is shown.

### US-5 Campaign drill-down (FR-4.3, FR-4.4)

As Priya, I want to sort and filter campaigns so that I can find the worst performers.

- Given the campaign table, when I sort by CPA descending and filter to Meta, then only Meta campaigns appear, highest CPA first.

- Given a campaign row, when I open it, then I see its daily metrics for the selected range.

### US-6 Anomaly alerts (FR-5.1 to FR-5.3)

As Priya, I want to be alerted to unusual changes so that I react before budget is wasted.

- Given a campaign whose daily spend is 3 times its 14-day average, when the daily job runs, then a High-severity alert is created with observed and expected values.

- Given normal day-to-day variation, when the job runs, then no alert is created.

- Given I dismiss an alert as a false positive, when the detector next runs for that campaign, then the dismissal is stored as a label for tuning.

### US-7 Ask for a report (FR-6.1 to FR-6.4)

As Meera, I want to ask for a weekly report in plain words so that I do not build slides by hand.

- Given I ask for last week’s performance, when the report is generated, then every figure cites a tool call and matches the dashboard for the same range.

- Given the model proposes a figure that no tool returned, when the validator runs, then the report is rejected and regenerated or flagged.

- Given I belong to Org A, when the model passes Org B’s id in a tool argument, then the tool ignores it and uses Org A from the verified token.

### US-8 Budget recommendations (FR-7.2, FR-7.3)

As Meera, I want reallocation suggestions with reasons so that I can move budget with confidence.

- Given Channel X has ROAS 2.1 and Channel Y has ROAS 4.0 with headroom, when recommendations run, then at least one suggestion moves budget from X to Y within the configured min and max.

- Given I reject a recommendation, when I reopen it, then it shows as Rejected with my name and time, and nothing changes in budgets.

## 8. Architecture preview and key trade-offs

AdPilot is a modular monolith for the .NET side, a separate Python AI service, and one MCP server that is the only door between the AI and tenant data. The detailed architecture document is the next deliverable; this is the shape the PRD commits to.

system architecture · 7 components, one data store

The browser talks only to the API. The API asks the AI service for a report, the AI service can read data only through MCP tools, and every path into SQL Server carries the tenant.

How a report stays inside one tenant

- The user’s JWT carries OrganizationId and role; the API forwards it to the AI service.

- The AI service connects to the MCP server with that token and receives only the tools that role may use.

- The model chooses a tool and arguments; the MCP server ignores any tenant value in those arguments and uses the token’s.

- The tool runs a typed, row-capped query through the same tenant-filtered data layer as the API.

- The validator checks that every number in the draft appears in a tool result before the report is saved.

### Key decisions and trade-offs

| Decision | Choice for v1 | Why | What you give up |
| --- | --- | --- | --- |
| Service shape | Modular monolith (API and worker as two processes from one .NET solution), plus the Python AI service | One codebase to test and review in 10 days; the AI service is separate because its language and scaling differ | Cannot scale each module independently until it is split |
| Tenancy | Shared database and schema, OrganizationId on every row, plus SQL Server row-level security | Simplest to build and to prove isolated with tests | Weaker blast-radius isolation than a database per tenant; DeltaX itself runs many multi-tenant SQL Server databases, so database-per-tenant is the documented scale-up path |
| MCP server language | C#, inside the .NET solution | Reuses authentication, authorization and the tenant-filtered data layer, so the check lives in one place | Python AI service and C# tool server mean two languages on the AI path |
| Data source | Mock connectors behind a real interface | Reliable demos, no approval delays | Real API quirks (rate limits, schema drift) are discovered later |
| Anomaly detection | Rolling baseline with a robust statistic (median and MAD) | Explainable, needs no training data, easy to unit test | Misses seasonality; a model is a later phase |
| Budget optimization | Rules on marginal ROAS and pacing, human approves | Defensible and explainable in an interview | Not a learned optimizer; documented as Phase 2 upgrade path |
| Caching | Redis for dashboard aggregates, invalidated after each sync | Dashboard p95 target; sync is daily so staleness is bounded | Cache invalidation is one more thing to test |

## 9. Risks, assumptions and open questions

The biggest risk is not technical: it is spending placement-prep days on AdPilot instead of DeltaX’s actual hiring rounds.

| Risk | Likelihood | Impact | Mitigation |
| --- | --- | --- | --- |
| Time drain from coding during prep | High | High | Cap AdPilot at about 1.5 hours a day; Antigravity writes code, you review; documentation counts as progress |
| Real ad APIs need approvals and tokens | High | Medium | Mock connectors behind a real interface; document the OAuth flow only |
| Tenant data leak through MCP or AI | Medium | Critical | Tenant from verified token only, read-only allow-listed tools, row caps, cross-tenant test suite |
| LLM invents numbers | Medium | High | Tool-grounded generation, citation per figure, validator, low temperature |
| Over-scoping across too many modules | High | High | Phase gates; nothing from Phase 2 starts before Phase 1 passes its acceptance criteria |
| AI-generated code drifts from the design | Medium | Medium | Each prompt cites requirement IDs; every delivery is reviewed against this PRD before merging |
| Anomaly false alarms erode trust | Medium | Medium | Conservative defaults, dismissal feedback, severity levels |

Assumptions

- v1 uses synthetic data; no real advertiser data is touched.

- A single reporting currency per organization.

- Daily granularity is enough for v1; hourly data is a later phase.

- A free-tier or local LLM is acceptable for development; the model is swappable behind one interface.

Open questions for you

- ☐ Which LLM do you want to start with (a hosted API, or a local model in Docker)?

- ☐ Is Antigravity connected to a repository, and which structure do you prefer: monorepo or one repo per service?

- ☐ Do you want ELK in the prototype, or only structured logs now and ELK later?

- ☐ How many hours per day can you realistically give AdPilot over the 10 days?

## 10. Roadmap, module workflow and next steps

The 10 days split into four phases; documentation is complete before code starts, and each gate must pass before the next phase begins.

10-day roadmap · 4 phases, 3 gates

At about 1.5 hours a day you have roughly 15 hours in total, so the Insight phase is the ambitious one. Antigravity does the typing; your time goes to reviewing against the requirement IDs. Treat the cut order above as pre-agreed, not as failure.

Workflow for every module

- Business problem: why this module exists and who uses it.

- Functional and non-functional requirements, linked to the IDs in this PRD.

- Architecture: components, data, and the trade-offs behind them.

- Dependencies: what must exist first.

- Tasks: small, independently testable, each with its own acceptance test.

- Antigravity prompt: context, requirement IDs, files to touch, definition of done.

- Review: your code review against the PRD, then fixes before the gate.

Next steps

- ☐ Read this PRD and answer the open questions in section 9; comment anywhere you disagree.

- ☐ Next deliverable: architecture document with ADRs and the MCP tool catalogue.

- ☐ Then: SQL Server schema and ERD, including the tenant and audit tables.

- ☐ Then: OpenAPI contract for modules M1 to M4.

- ☐ Then: Task 0 for Antigravity, a repository scaffold with Docker Compose that runs the whole stack locally.
