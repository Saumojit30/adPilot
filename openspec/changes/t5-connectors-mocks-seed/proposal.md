# T5 — Connector interface, mock connectors, seed generator

Status: IMPLEMENTED 2026-12-20 — user approved all five
recommendations (decision 1 explicitly after discussion). Change
stays unarchived until CI verification + user review. Backlog task T5 in `docs/task-backlog.md`
(depends on T1; FR-2.1 to FR-2.3; done when "deterministic seed
with the 3 seeded anomalies"). T0–T3 are done, archived and
CI-verified; T4 (roles/invitations/switch/audit) is implemented
locally (`6904325`), unarchived pending CI + review. T5 is
designed on top of T4: it consumes the completed permission
matrix and writes the `adaccount.connected` audit action T4
reserved. One change per task under the OpenSpec discipline
(user instruction 2026-12-20).

## Why

Everything after T5 reads ad-platform data, and nothing yet
produces any. T6 (normalizer, idempotent ingestion, sync worker)
needs a connector contract to fetch through; T7 analytics, T10
anomaly detection and the demo all need deterministic data with
known anomalies planted in it (data-model "Seed data and seeded
anomalies": the detector is judged on this dataset). T3 built a
read-only `GET /ad-accounts` sample endpoint to prove tenant
plumbing, but there is still no way to connect an account, no
credential storage story beyond an `EncryptedCredential` column,
and no seed data — a fresh clone boots to an empty system.

T5 is also the first task that handles a third-party secret.
FR-2.1/NFR-2 require the credential encrypted at rest and never
returned; getting the encryption/key-management shape wrong
here means real OAuth tokens (FR-2.5, Phase 3) inherit the
mistake. The design pins the threat model explicitly.

## What changes

Per `docs/task-backlog.md` T5, `docs/prd.md` FR-2.1–FR-2.3,
FR-2.4 (health fields only), US-2, `docs/api-contract.md`
Ad accounts catalogue, `docs/data-model.md` (AdAccount, seed
data), `docs/architecture.md` §2–§4, ADR-008:

- **`IChannelConnector`** in Application (architecture §2):
  list accounts, list campaigns, fetch daily metrics for a
  date range (FR-2.2), async + cancellation + pagination.
  Returns platform-shaped raw records; the canonical/unified
  schema begins in T6's normalizer, not here (decision 2).
- **Three mock connectors** (Google, Meta, Amazon) in
  Infrastructure behind the interface (ADR-008), sharing one
  deterministic generator: same seed → same campaigns and
  metrics on every machine and run, weekday pattern, per-
  platform field shapes/units, and the 3 seeded anomalies from
  data-model (FR-2.3). Failure/rate-limit simulation seam for
  T6 retry tests (decision 5).
- **Connect/disconnect endpoints** completing the catalogue:
  `POST /ad-accounts` and `DELETE /ad-accounts/{id}` (Admin+,
  new `adaccounts.write` permission; Analyst gets 403 per
  US-2), duplicate/reconnect rules, channel validation, audit
  rows `adaccount.connected` / `adaccount.disconnected`
  same-transaction (T4 D4 rule). `GET /ad-accounts[/{id}]`
  DTO gains connection-health fields (FR-2.4); values stay
  null until T6 syncs. Credential never in any DTO or log
  (T3 rule, US-2).
- **Credential encryption at rest** (FR-2.1, NFR-2): mechanism
  is decision 1; key from configuration, fail-fast outside
  Development exactly like the T2 signing key; threat model
  stated in design §5.
- **Seed generator**: the data-model demo dataset — Orgs A/B/C,
  users with roles, two connected ad accounts per org with
  encrypted mock credentials — idempotent, guarded so it
  cannot run in production, tenant-scoped per org under T3
  rules. Campaign/metric rows are *not* seeded directly;
  they materialize when T6 syncs the mock connectors
  (decision 3).

## Scope out (explicit)

- Real platform APIs and OAuth (FR-2.5 is Could/Phase 3;
  ADR-008, architecture A6: v1 synthetic only).
- Normalizer, unified schema, idempotent upsert, SyncRun,
  RawIngestion writes, scheduled/manual sync, backfill,
  retry-with-backoff execution — all T6 (FR-3.x). The
  catalogue `POST /ad-accounts/{id}/sync` and
  `GET /ad-accounts/{id}/sync-runs` endpoints land in T6,
  not T5.
- Analytics (T7), frontend connect UI (T8/T9), anomaly
  detection (T10 — it consumes the seeded anomalies, T5 only
  plants them), MCP tools (T12).
- Currency conversion / FX rates (FR-3.4, T6); T5 stores the
  account currency as reported.
- Archiving T4 (separate step after its CI verification).

## Forbidden shortcuts

- No plaintext credential at rest, in logs, in audit
  DetailJson, or in any DTO — including error responses and
  the seed path.
- No non-deterministic randomness: no unseeded `Random`, no
  `string.GetHashCode()` seed derivation (randomized per
  process), no wall-clock dependence inside the generator
  (end date is a parameter).
- No tenant identity from client input on connect/disconnect;
  org comes from the validated token (T3 rule).
- No bypassing the permission matrix with inline role checks;
  controllers declare `adaccounts.write` (T4 rule).
- No seeding metrics/campaigns by writing tenant tables
  outside an explicit per-org tenant scope, and no seed path
  reachable in a production environment.
- No weakening RLS/EF filters to make seeding or connect
  easier; no `IgnoreQueryFilters` (T3 scan stays at zero).

## Decisions — RESOLVED 2026-12-20 (all recommendations approved)

1. **Credential encryption mechanism** — AES-256-GCM manual,
   key from config, ciphertext bound to the row *(rec.)* vs
   ASP.NET Data Protection API vs SQL Server Always
   Encrypted. Design §5.
2. **Mock data shape** — per-platform DTOs with native field
   names/units (Google `cost_micros`, Meta decimal spend +
   actions, Amazon cents/attributed sales) *(rec.)* vs one
   canonical shape from every connector. Design §3.
3. **Seed scope and depth** — data-model demo dataset
   (Orgs A/B/C, users, connected accounts; metrics arrive
   via T6 sync) *(rec.)* vs demo-org-only vs sample data
   auto-created on every signup. Design §6.
4. **Connect permission level** — Admin+ (`adaccounts.write`
   for Admin/Owner) per FR-2.1/US-2 *(rec.)* vs Analyst+.
   Design §4.
5. **Failure simulation timing** — build the fault seam
   (transient/rate-limit/auth failures) in T5, T6 consumes
   it *(rec.)* vs defer entirely to T6. Design §3.

## Impact

- New capability spec `ad-platform-connectors` (justified in
  design §1: identity = who you are, membership-access =
  authorization inside an org, tenant-context = isolation
  plumbing; this is the platform-integration boundary).
- One new permission constant + matrix rows; ungated-endpoint
  scan covers the new actions automatically.
- No schema migration expected: `AdAccount` already carries
  `EncryptedCredential`, `Status`, `LastSyncUtc`, `LastError`
  and `UX_AdAccount_External` (T1). If implementation finds a
  gap, it stops and reports rather than silently migrating.
- README roadmap/status and api-contract updated where the
  design adds catalogue detail (reconnect semantics).
