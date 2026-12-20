# T5 design — connectors, mocks, seed

Sources: `docs/task-backlog.md` T5 (FR-2.1–2.3; acceptance:
"Deterministic seed with the 3 seeded anomalies"), `docs/prd.md`
FR-2.1–2.4, US-2, FR-1.6 (account connect audited), NFR-2;
`docs/architecture.md` §2 (IChannelConnector in Application,
connectors in Infrastructure), §3 (permissions, validation,
time/money), §4 (pipeline), ADR-008; `docs/api-contract.md`
Ad accounts catalogue; `docs/data-model.md` AdAccount +
"Seed data and seeded anomalies"; T3 tenant-context and T4
membership-access designs (permission matrix, audit
fail-closed, reserved `adaccount.connected` action).

## 1. Capability boundary

New spec capability `ad-platform-connectors`. Identity answers
who you are, membership-access who may do what inside an org,
tenant-context how isolation is enforced. Connectors are the
outbound integration boundary — contract, mocks, credential
handling, seed data — and T6/T12 will cite this spec when they
consume it. Folding it into tenant-context would blur the
isolation spec; folding into membership-access would bury a
data-source contract inside an authorization spec.

T5/T6 boundary, pinned: T5 owns *fetching shape* (interface,
mocks, generator) and *connection management* (connect,
disconnect, credential storage, seed). T6 owns everything
that persists fetched data: RawIngestion, normalizer, upserts,
SyncRun, scheduling, retries, sync endpoints. T5 code never
writes Campaign, DailyCampaignMetric, SyncRun or RawIngestion
rows. The one deliberate exception is none — the seeder does
not write them either (§6, decision 3).

## 2. Connector abstraction (FR-2.2)

`IChannelConnector` in `AdPilot.Application` (architecture
§2); implementations in Infrastructure. One implementation
per `Channel` (Google/Meta/Amazon, Domain enum from T1),
resolved by channel through a small factory/registry so T6's
worker asks for "the connector for this account" without
knowing concrete types.

```csharp
public interface IChannelConnector
{
    Channel Channel { get; }

    Task<IReadOnlyList<ChannelAccount>> ListAccountsAsync(
        ChannelCredential credential, CancellationToken ct);

    Task<ChannelPage<ChannelCampaign>> ListCampaignsAsync(
        ChannelCredential credential, string externalAccountId,
        PageRequest page, CancellationToken ct);

    Task<ChannelPage<RawDailyMetric>> FetchDailyMetricsAsync(
        ChannelCredential credential, string externalAccountId,
        DateOnly from, DateOnly to, PageRequest page,
        CancellationToken ct);
}
```

Rules:

- **Async + cancellation everywhere.** Every method takes a
  `CancellationToken`; implementations honour it (mock checks
  between generated days). T6's worker shutdown depends on it.
- **Credential is an opaque value** (`ChannelCredential`
  wrapping the decrypted secret string). The connector never
  sees the encrypted form, never logs the credential, and the
  type's `ToString()` is redacted so accidental interpolation
  cannot leak it. Decryption happens in exactly one place
  (§5) immediately before the call.
- **Pagination is in the contract from day one**, even though
  mocks fit in one page by default: `PageRequest(PageToken?,
  PageSize)` in, `ChannelPage<T>(Items, NextPageToken?)` out.
  Real platform APIs paginate; retrofitting the signature in
  Phase 3 would break T6. Mocks honour `PageSize` by slicing
  deterministically so T6's paging loop is testable in T5's
  contract suite. `ListAccounts` is unpaged (account lists
  are small on every platform; flagged as a simplification).
- **Date range is inclusive both ends**, `DateOnly`, matching
  api-contract date conventions; `from > to` and ranges over
  366 days are rejected by the caller-side validator
  (architecture §3) and defensively by the mock. Metric dates
  are in the *account's* timezone (platforms report that
  way); the mock treats the requested dates as account-local
  dates and returns exactly those dates — timezone conversion
  is a real-connector concern, recorded here so T6 does not
  invent one.
- **Errors are typed**, not raw exceptions from an SDK:
  `ConnectorAuthException` (permanent, credential rejected),
  `ConnectorRateLimitedException` (carries `RetryAfter`),
  `ConnectorTransientException` (retryable). T6's backoff
  (FR-3.5) keys off these types; no other exception type may
  escape a connector for an expected platform failure.
- **No tenant knowledge.** The connector knows channel,
  credential and external ids only — never OrganizationId.
  Tenant scoping is the caller's job under T3 rules; this
  keeps the interface honest for Phase 3 real connectors.

## 3. Platform shape vs canonical shape (decision 2)

Architecture §4 says the connector "returns raw records", the
raw payload is stored as JSON, and "the normalizer maps
channel fields to the unified schema (for example Google cost
in micros divided by 1,000,000)"; US-3 repeats the micros
example as a normalizer test. Architecture §3's "micros and
cents converted inside connectors" contradicts that. This
design follows §4 + US-3 (two sources, and the one with a
testable scenario): **platform shape ends at the connector;
canonical shape begins in T6's normalizer.**

So `RawDailyMetric` carries channel, external campaign id,
date, and the platform-native payload (typed per-platform DTO
serialized to JSON for RawIngestion replay):

- **Google:** `cost_micros` (int64), `impressions`, `clicks`,
  `conversions` (fractional), `conversions_value`, currency.
- **Meta:** `spend` (decimal string), `impressions`,
  `clicks`, `actions[]` (conversions inside an action list,
  as the real API shapes it), `action_values[]` for revenue.
- **Amazon:** `cost` in cents, `impressions`, `clicks`,
  `purchases` (integer conversions), `attributed_sales`.

Decision 2 (RESOLVED: per-platform shapes). Options considered: (a) per-platform shapes as above
*(recommended)* — T6's normalizer does real, testable mapping
work, RawIngestion replay means something, and the mock
teaches the actual integration problem; (b) one canonical DTO
from every connector — simpler T5, but T6's normalizer becomes
a pass-through and US-3's micros scenario is untestable.
Cost of (a) is three small DTOs and generator formatters;
that is the point of the exercise.

`ChannelAccount` (discovery) carries external id, display
name, currency, timezone. `ChannelCampaign` carries external
campaign id, name, status, daily budget in platform units.
Campaign *upsert* is T6; T5 only lists.

## 4. Mock connectors and deterministic generator (FR-2.3)

One shared generator in Infrastructure; three thin mock
connectors format its output per platform (§3). The seeder
(§6) and mocks share the generator so seeded accounts and
fetched data always agree (data-model requirement).

**Determinism rules (binding):**

- Seed derived per ad account: SHA-256 over a canonical
  string (`channel|externalAccountId|generatorVersion`) →
  64-bit seed. Never `string.GetHashCode()` (randomized per
  process — same account would generate different data after
  every restart).
- Own PRNG (SplitMix64 or xoshiro256**), implemented in-repo
  with known-answer tests. Not `System.Random`: its seeded
  algorithm is an implementation detail we do not control
  across runtime versions, and "same seed → same data" is
  the acceptance criterion. No unseeded randomness anywhere.
- No wall clock inside the generator: the history window end
  date is a parameter. Seed/demo passes yesterday (UTC);
  tests pin a fixed end date. Same inputs → byte-identical
  output, on any machine, forever (generator version in the
  seed string makes deliberate changes explicit).
- Floating point: generate with integer/decimal arithmetic
  where values are money; noise factors derived from PRNG
  integers scaled by fixed divisors, so results do not depend
  on platform floating-point behaviour.

**Data shape (data-model):** 6 campaigns per account with
stable names per channel (e.g. Google "Brand Search",
"Generic Search", …; Meta "Prospecting", …; Amazon
"Sponsored Products", …), 60 days of history ending at the
window end. Daily values: per-campaign base spend, weekday
pattern (weekend ≈ 20% lower), mild trend, ±10% noise;
impressions/clicks/conversions/conversion-value derived from
per-campaign CTR/CVR/ROAS parameters so ratios stay
realistic and internally consistent (conversions ≤ clicks,
spend = clicks × CPC within rounding). One campaign per
account is Paused with zero recent spend so status handling
is exercised. Account currencies differ by seed org (INR for
Org A, USD for Org B) to exercise FR-3.4 later.

**Seeded anomalies (acceptance criterion), exactly as
data-model:** spend ×3 on Org A Google Brand Search at window
day 52; CTR −60% on Org A Meta Prospecting at day 55;
conversions → 0 with spend continuing on Org B Amazon
Sponsored Products at day 57. Weekend dip and a +10% noise
day (Org C, day 50) are planted as must-not-alert controls.
Anomalies key off the seed accounts' external ids, so a
user-connected mock account with a different external id gets
clean data — the anomaly schedule is data, not a code path
per org. Day offsets are relative to window start so the
pattern survives whenever the seed runs.

**Credential validation in mocks:** `ListAccountsAsync`
accepts any non-empty credential and returns the account(s)
the credential "owns" — for seed credentials, exactly the
seeded account; for arbitrary credentials, one synthetic
account derived deterministically from the credential hash
(so connect-flow demos work with any typed secret, and the
same secret always discovers the same account). Empty
credential → `ConnectorAuthException`. This is a mock
simplification, stated plainly: real validation arrives with
real OAuth (FR-2.5).

**Failure simulation seam (decision 5 — RESOLVED: seam in T5):** mock connectors
accept an injected fault plan (options object): fail the
next N calls with transient errors, return rate-limited with
a `RetryAfter`, or reject auth permanently; default is no
faults, and the seed/demo path never enables it. Options:
(a) build the seam in T5 *(recommended)* — the exception
taxonomy (§2) is T5's contract, and T6's retry tests
(FR-3.5, US-3 "one account fails, others update") need a
controllable failure source from day one; (b) defer to T6 —
T6 then modifies T5's mocks while building retry logic,
blurring the change boundary. The seam is test-only surface:
not reachable from any endpoint or config file in a deployed
environment.

## 5. Connection management and credential encryption (FR-2.1)

Endpoints (api-contract catalogue; base `/api/v1`):

| Endpoint | Permission | Behaviour |
|---|---|---|
| `POST /ad-accounts` | `adaccounts.write` (Admin+) | Connect: validate channel + credential via connector discovery, encrypt + store, audit |
| `GET /ad-accounts`, `GET /ad-accounts/{id}` | `adaccounts.read` (Viewer+, exists T3) | DTO extended with status, lastSyncUtc, lastError (FR-2.4) |
| `DELETE /ad-accounts/{id}` | `adaccounts.write` (Admin+) | Disconnect; `?purge=true` hard-deletes |

- **Permission (decision 4 — RESOLVED: Admin+):** new constant
  `adaccounts.write` granted to Admin and Owner only.
  FR-2.1 says "Admins connect"; US-2 pins Analyst → 403 and
  US-1 pins Viewer hidden + rejected. Options: (a) Admin+
  *(recommended, matches both stories)*; (b) Analyst+ —
  contradicts US-2 verbatim. Matrix tests gain rows; the
  ungated-endpoint scan covers the new actions.
- **Connect flow:** body `{channel, externalAccountId,
  credential, displayName?}` — tenant never in body (T3).
  Channel parsed case-insensitively against the enum;
  unknown → 400 `validation.failed` with field error. The
  connector's `ListAccountsAsync` validates the credential
  and that the external id is discoverable; auth failure →
  400 `adaccount.credential_rejected` (not 401 — the caller
  is authenticated; the *platform* credential is bad).
  Currency/display name default from discovery, overridable
  display name only. Status `Connected`, `LastSyncUtc` null
  until T6's first sync — US-2's "appears as Connected with
  a last-sync time" is satisfied from T6 onward; T5 shows
  Connected with null last-sync rather than faking a sync
  that never ran. Flagged deviation, honest-label rule.
- **Duplicate/reconnect:** `UX_AdAccount_External`
  (OrganizationId, Channel, ExternalAccountId) is the floor.
  POST for an already-Connected account → 409
  `adaccount.already_connected`. POST for a Disconnected
  account is the reconnect/rotation path: replaces the
  encrypted credential, status back to Connected, clears
  LastError, audit `adaccount.connected` with
  `reconnected: true` in DetailJson. This gives credential
  rotation without inventing a PATCH endpoint the catalogue
  does not have.
- **Disconnect:** sets Status `Disconnected` and **wipes
  `EncryptedCredential`** (a disconnected account must not
  retain a usable secret); campaign/metric data kept.
  `purge=true` hard-deletes the account and its campaigns/
  metrics in one transaction under the tenant scope
  (children first if FKs are Restrict — implementation
  checks T1 FK config and reports if it differs). Audit
  `adaccount.disconnected` with `purged` flag, same
  transaction, fail-closed (T4 D4). Cross-tenant id →
  identical 404 (T3 pattern). Disconnecting an already
  disconnected account → 409 `adaccount.already_disconnected`
  (purge of a disconnected account is allowed).
- **DTO rule:** credential (plain or encrypted) is never
  selected into any DTO — the T3 store projection already
  enforces this; a scan/test pins that no AdAccount DTO type
  has a credential-shaped member, and connect/disconnect
  responses are asserted credential-free.

**Encryption (decision 1 — RESOLVED: AES-256-GCM manual).** Options considered:

(a) **AES-256-GCM, manual, key from configuration**
*(recommended)*. 256-bit key as base64 in
`Connectors:CredentialEncryptionKey` (env
`ADPILOT_CREDENTIAL_ENCRYPTION_KEY`; Key Vault in Azure per
NFR-2). Per-credential random 96-bit nonce; stored format
`v1:<base64(nonce‖ciphertext‖tag)>` in the existing
`EncryptedCredential` column — version prefix makes future
algorithm/key rotation a data migration, not a flag day.
Additional authenticated data binds ciphertext to its row:
AAD = `OrganizationId|Channel|ExternalAccountId`, so a
ciphertext copied to another tenant's row fails decryption
instead of silently working. Small, explicit, fully
unit-testable, and the interview story is clean.

(b) **ASP.NET Data Protection API** (`IDataProtector`).
Framework-standard, rotation built in — but the default key
ring is ephemeral per container; without persisted shared
key storage (DB/blob + cert encryption) every restart or
second instance makes stored credentials undecryptable.
That infrastructure is real work and a classic silent-
failure trap in Compose demos.

(c) **SQL Server Always Encrypted.** Strongest at-rest
story, but driver/key-store complexity, breaks the SQLite
test substitute, and is disproportionate for mock
credentials in v1. Phase 3 revisit if real tokens land.

**Threat model, honestly:** encryption at rest protects
against database-only disclosure (backup leak, SQL injection
read, stolen snapshot) — the attacker gets ciphertext
without the app-tier key. It does **not** protect against
application compromise: the running app must decrypt to call
the platform, so an attacker with code execution or the
config key has the credentials. It also does not replace
RLS/tenant isolation (a cross-tenant read still returns
ciphertext, and AAD binding makes it useless elsewhere).
Key handling mirrors the T2 signing key: outside
Development, missing/invalid key = fail-fast startup;
Development generates an ephemeral key with a loud warning
(credentials then do not survive restart — Compose sets a
real dev key via `.env`, documented in `.env.example`).
Decrypt failure (wrong key, tampered ciphertext) surfaces
as account Status `Error` + LastError at sync time (T6),
never as a 500 leaking crypto detail, and never logs the
ciphertext.

## 6. Seed generator (decision 3)

Options (RESOLVED: data-model demo dataset): (a) **data-model demo dataset** *(recommended)*:
Orgs A (INR), B (USD), C; users per data-model including
Org C's two users for role differences; two connected ad
accounts per org (Google+Meta; Amazon in Org A per
data-model — implementation follows data-model exactly and
reports any ambiguity rather than inventing accounts);
mock credentials encrypted through the real §5 path.
Ambiguity resolved in implementation: data-model seed text says
"Amazon in Org A" but its anomaly table requires Org B Amazon
(conversions→0 day 57); the anomaly table is the acceptance
criterion, so Org B carries Google+Amazon, Org A Google+Meta.
Campaigns/metrics are **not** written by the seeder — they
materialize deterministically when T6 syncs, which also
proves the pipeline on the demo dataset instead of bypassing
it. (b) Demo-org-only: less isolation/role test value,
contradicts data-model. (c) Sample data auto-created on
every signup: product behaviour nobody asked for; pollutes
real orgs, complicates every count assertion downstream.

Mechanics:

- **Invocation:** explicit only — `AdPilot.Api --seed`
  argument (seeds, then exits) and/or `Seed:Enabled=true`
  config for Compose demo. Never implicit on startup.
- **Production guard (binding):** refuses to run unless
  environment is Development *or* an explicit
  `Seed:AllowNonDevelopment=true` override is set; refusal
  is a loud startup failure, not a silent skip. Seeded
  users have documented dev-only passwords (README +
  `.env.example` note; password satisfies the T2 policy);
  the guard is what makes known passwords acceptable.
- **Idempotent:** natural keys everywhere — org by name,
  user by email, membership by (org, user), ad account by
  (org, channel, external id). Re-running creates nothing
  twice, does not reset passwords or roles an operator
  changed, and reports created-vs-existing counts. A
  second-run test asserts row counts unchanged.
- **Tenant discipline:** org + Owner membership created via
  the same server-set-context bootstrap pattern as T2/T4;
  per-org work (memberships, ad accounts) runs inside an
  explicit `ITenantScope` for that org (T3 job-scope shape),
  so EF filter, SaveChanges rules and RLS session context
  all see a normal tenant write. No `IgnoreQueryFilters`,
  no raw SQL, no migrator-login writes.
- **Deterministic identities:** fixed external account ids
  for seed accounts (the anomaly schedule keys off them,
  §4); user/org GUIDs may be generated (nothing depends on
  them), but emails, names, roles, currencies and external
  ids are fixed constants in one seed-definition file.

## 7. Test plan

Local (SQLite substitute — proves application logic only,
never RLS; labelled as such):

- **Generator determinism:** same seed/end-date → identical
  serialized output across two runs; different account →
  different data; PRNG known-answer vectors; seed-derivation
  stability (no GetHashCode).
- **Snapshot/golden test:** hash of the full 60-day output
  for a pinned seed account + end date. Brittle by design —
  any generator change must consciously update the golden
  hash, which is the review checkpoint for data changes.
- **Anomaly presence:** the 3 seeded anomalies exist at the
  pinned offsets with the pinned magnitudes; weekend dip
  and noise-day controls present; non-seed account has no
  anomalies.
- **Connector contract suite:** abstract tests every mock
  passes — determinism, inclusive date range, pagination
  slicing + next-token termination, cancellation honoured,
  unknown external id error, empty credential →
  `ConnectorAuthException`, metric invariants
  (non-negative, conversions ≤ clicks), platform shape
  assertions (Google micros are integers ≫ spend, Meta
  actions shape, Amazon cents).
- **Connect/disconnect API:** Admin connects (201, no
  credential in response), Analyst/Viewer 403 (US-2/US-1),
  duplicate 409, reconnect-after-disconnect rotates,
  disconnect wipes credential (asserted in DB), purge
  deletes, cross-tenant 404, unknown channel 400, bad
  credential 400, audit rows written, credential absent
  from logs (smoke assertion like T4's token redaction).
- **Encryption:** round-trip; tampered ciphertext fails;
  ciphertext transplanted to another org/channel/external
  id fails (AAD); wrong key fails; stored value never
  equals/contains plaintext; fail-fast outside Development
  with missing key.
- **Seed:** run twice → counts unchanged; guard refuses in
  non-Development without override; seeded users can log in
  and see only their org's accounts.

CI-only (Testcontainers, real SQL Server — written in T5,
skip locally with DockerUnavailable, run on next push):

- Connect/disconnect/purge under real RLS (cross-tenant
  invisibility of the account row itself, BLOCK predicates
  on writes).
- `UX_AdAccount_External` rejection at the database level
  under concurrent duplicate connects.
- Seed run against real SQL Server: bootstrap + per-org
  scopes + RLS session context end to end; second run
  idempotent there too.
- Audit append-only grant holds for the two new actions
  (extends T4's CI test shape).

BDD: US-2 scenarios added to Specs (Admin connects, Analyst
403, credential never returned), SQLite-labelled like T4's.

## 8. Acceptance mapping

- FR-2.1: connect endpoint Admin+, encrypted at rest,
  never returned — §5 tests. US-2 scenarios pass (last-sync
  time from T6, flagged §5).
- FR-2.2: one interface, three implementations, contract
  suite — §2/§7.
- FR-2.3 + backlog acceptance: deterministic generator,
  3 seeded anomalies at pinned offsets — §4/§7 golden +
  anomaly tests.
- FR-2.4: health fields in DTO (values from T6).
- FR-1.6: `adaccount.connected` (T4-reserved) +
  `adaccount.disconnected` audit, fail-closed.
- NFR-2: encryption at rest + key handling — §5 threat
  model; no secret committed (`.env.example` placeholder
  only).

## 9. Risks and honest limits

- Mock realism is bounded: real platforms have attribution
  windows, restated conversions, partial days and quota
  shapes the mock does not model (ADR-008 consequence).
  The interface absorbs most of that in Phase 3; the
  pagination/error taxonomy is the hedge.
- Deterministic data can overfit T10's detector to the
  planted anomalies; data-model already judges the detector
  on this dataset, so the risk is accepted and named.
- Ephemeral Development encryption key means locally
  connected accounts break across restarts unless Compose
  env key is set — documented, same trade-off as the T2
  signing key.
- Seed passwords are known constants; the production guard
  (§6) is the only thing between them and a deployed
  environment, so its test is a first-class acceptance
  item, not an afterthought.
