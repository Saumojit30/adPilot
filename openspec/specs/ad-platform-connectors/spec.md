# ad-platform-connectors Specification

## Purpose
Channel connector interface, deterministic Google/Meta/Amazon mocks with seeded anomalies, AES-256-GCM credential storage, connect/disconnect/purge, and demo seed data (T5).

## Requirements

### Requirement: One connector interface per channel (FR-2.2)

Each channel (Google, Meta, Amazon) SHALL implement the
single `IChannelConnector` contract: list accounts, list
campaigns, fetch daily metrics for an inclusive date range —
async, cancellable, paginated, with typed auth/rate-limit/
transient errors. Connectors SHALL return platform-shaped raw
records and SHALL NOT know the tenant.

#### Scenario: Contract suite passes for every mock

- **WHEN** the abstract connector contract tests run against
  each mock connector
- **THEN** determinism, inclusive ranges, pagination,
  cancellation and typed errors all hold

#### Scenario: Platform units are preserved

- **WHEN** Google daily metrics are fetched
- **THEN** cost is reported in micros in the raw record, for
  T6's normalizer to convert (US-3)

### Requirement: Mock data is deterministic with seeded anomalies (FR-2.3)

Mock connectors SHALL generate identical campaigns and metrics
for the same account seed and window end date on every run
and machine, including the three seeded anomalies from
data-model (spend spike, CTR drop, conversions to zero) at
their pinned day offsets for the seed accounts.

#### Scenario: Same seed, same data

- **WHEN** metrics are fetched twice for one account and
  window, across process restarts
- **THEN** the serialized results are byte-identical

#### Scenario: Seeded anomalies are present

- **WHEN** the seed accounts' 60-day windows are fetched
- **THEN** spend is tripled on day 52 (Org A Google), CTR is
  down 60% on day 55 (Org A Meta), and conversions are zero
  with spend continuing on day 57 (Org B Amazon)

### Requirement: Credentials are encrypted and never returned (FR-2.1)

Ad-account credentials SHALL be stored only as authenticated
ciphertext bound to the account row, with the key from
configuration and startup failing fast outside Development
when it is missing. No API response, DTO, log line or audit
record SHALL contain the credential, plain or encrypted.

#### Scenario: Connect stores ciphertext only

- **WHEN** an Admin connects an account
- **THEN** the stored value is versioned ciphertext that does
  not contain the plaintext, and the 201 response has no
  credential field (US-2)

#### Scenario: Transplanted ciphertext fails

- **WHEN** a ciphertext is copied to another organization's
  account row and decryption is attempted
- **THEN** decryption fails instead of yielding the secret

### Requirement: Only Admins connect or disconnect accounts (FR-2.1)

Connect and disconnect SHALL require the `adaccounts.write`
permission (Admin and Owner). Duplicate connects SHALL return
409, reconnecting a disconnected account SHALL rotate its
credential, disconnect SHALL wipe the stored credential, and
both actions SHALL write same-transaction audit rows.

#### Scenario: Analyst cannot connect

- **WHEN** an Analyst calls `POST /ad-accounts`
- **THEN** the response is 403 and no account is created
  (US-2)

#### Scenario: Disconnect wipes the credential

- **WHEN** an Admin disconnects an account without purge
- **THEN** its status is Disconnected, its stored credential
  is empty, its data is kept, and an
  `adaccount.disconnected` audit row exists

### Requirement: Seed data is idempotent and production-guarded

The seeder SHALL create the data-model demo dataset (Orgs
A/B/C, users, connected accounts) idempotently by natural
keys under explicit per-org tenant scopes, and SHALL refuse
to run outside Development without an explicit override.

#### Scenario: Second seed run changes nothing

- **WHEN** the seeder runs twice against the same database
- **THEN** organization, user, membership and ad-account
  counts are unchanged after the second run

#### Scenario: Production guard refuses

- **WHEN** seeding is invoked in a non-Development
  environment without the explicit override
- **THEN** startup fails loudly and nothing is seeded
