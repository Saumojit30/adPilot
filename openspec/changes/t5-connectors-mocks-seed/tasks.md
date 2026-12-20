# T5 tasks — connectors, mocks, seed

Awaiting user approval of the five decisions in proposal.md
(recommendations marked). Archive only after CI verification
+ user review, as with T2–T4. Order: guards/contract tests
first where practical, then implementation, then CI-bound
items written and labelled.

## 1. Connector contract (FR-2.2)

- [ ] 1.1 `IChannelConnector` + DTOs (`ChannelAccount`,
      `ChannelCampaign`, `RawDailyMetric`, `ChannelPage<T>`,
      `PageRequest`, `ChannelCredential` with redacted
      ToString) in Application; typed connector exceptions
      (auth / rate-limited with RetryAfter / transient)
- [ ] 1.2 Connector registry/factory resolving by `Channel`;
      DI registration in Infrastructure + Api/Worker hosts
- [ ] 1.3 Abstract connector contract test suite (design §7)
      written against the interface before mocks exist

## 2. Deterministic generator + mocks (FR-2.3)

- [ ] 2.1 PRNG (SplitMix64/xoshiro) with known-answer tests;
      SHA-256 seed derivation per account; no GetHashCode,
      no unseeded Random, no wall clock (scan or test pins)
- [ ] 2.2 Generator: 6 campaigns/account, 60-day window,
      weekday pattern, derived CTR/CVR/ROAS-consistent
      metrics, one Paused campaign, per-channel campaign
      catalogue (design §4)
- [ ] 2.3 Seeded anomalies at pinned offsets (spend ×3 day
      52, CTR −60% day 55, conversions 0 day 57) + weekend
      dip and noise-day controls; keyed to seed external ids
- [ ] 2.4 Three mock connectors formatting platform-native
      shapes (Google micros, Meta spend+actions, Amazon
      cents/attributed sales); credential validation and
      deterministic synthetic account discovery (design §4)
- [ ] 2.5 Fault-plan seam (transient / rate-limit / auth,
      default off, unreachable from endpoints/config) —
      decision 5
- [ ] 2.6 Determinism + golden-hash snapshot + anomaly
      presence tests; contract suite green for all 3 mocks

## 3. Credential encryption (FR-2.1, NFR-2)

- [ ] 3.1 `ICredentialProtector` in Application, AES-256-GCM
      implementation in Infrastructure (decision 1):
      `v1:` format, random nonce, AAD bound to
      org|channel|external id
- [ ] 3.2 Key config `Connectors:CredentialEncryptionKey`
      (env `ADPILOT_CREDENTIAL_ENCRYPTION_KEY`); fail-fast
      outside Development, ephemeral-with-warning in
      Development (T2 signing-key pattern); `.env.example`
      updated, no real key committed
- [ ] 3.3 Encryption tests: round-trip, tamper, transplant
      (AAD), wrong key, plaintext never in stored value

## 4. Connect / disconnect endpoints (FR-2.1, FR-2.4, US-2)

- [ ] 4.1 `adaccounts.write` permission (Admin/Owner),
      matrix rows + tests; ungated-endpoint scan covers new
      actions
- [ ] 4.2 `POST /ad-accounts`: channel validation, connector
      credential validation, encrypt+store, duplicate 409,
      reconnect-after-disconnect rotation, audit
      `adaccount.connected` same-transaction
- [ ] 4.3 `DELETE /ad-accounts/{id}`: disconnect wipes
      credential, `purge=true` hard-deletes with children,
      already-disconnected 409, audit
      `adaccount.disconnected`, cross-tenant identical 404
- [ ] 4.4 `GET /ad-accounts[/{id}]` DTO: status/lastSyncUtc/
      lastError added; credential-free DTO scan/test pin
- [ ] 4.5 API tests: US-2 matrix (Admin ok, Analyst/Viewer
      403), bad credential 400, unknown channel 400,
      credential absent from responses and logs
- [ ] 4.6 api-contract.md reconnect semantics + README
      roadmap/status updated

## 5. Seed generator

- [ ] 5.1 Seed definition (Orgs A/B/C, users/roles,
      currencies, two accounts per org, fixed external ids,
      dev-only passwords) in one file (design §6, decision 3)
- [ ] 5.2 Seeder: bootstrap org creation, per-org tenant
      scopes, accounts connected through real encryption
      path; idempotent by natural keys with created/existing
      report
- [ ] 5.3 Invocation + production guard (`--seed` /
      `Seed:Enabled`; refuse non-Development without
      explicit override, loud failure)
- [ ] 5.4 Seed tests: run-twice counts unchanged, guard
      refusal, seeded login + org isolation of accounts

## 6. BDD + CI-bound tests

- [ ] 6.1 Reqnroll US-2 scenarios (SQLite substitute,
      labelled)
- [ ] 6.2 Testcontainers tests written (skip locally):
      connect/disconnect/purge under RLS, unique-index
      concurrent duplicate, seed end-to-end on SQL Server +
      idempotent rerun, audit grant for new actions
- [ ] 6.3 Live smoke: health endpoints, unauthenticated
      connect 401, seeded demo login, credential absent
      from logs

## 7. Close-out

- [ ] 7.1 `openspec validate --all` passes; decisions
      recorded as resolved in proposal/design
- [ ] 7.2 Commit feat + docs(openspec) record; push and CI
      verification are separate steps (PAT required)
- [ ] 7.3 Archive change after CI green + user review
