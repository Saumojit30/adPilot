# T4 tasks — roles, invitations, switch, audit

User approved all six recommended decisions 2026-12-20; implemented
2026-12-20. Archive (8.5) only after CI green + user review.
Order: guards/scans and failing tests first where practical,
then implementation, then CI-bound items written and labelled.

## 1. Permission matrix (FR-1.5)

- [x] 1.1 Extend `Permissions` with T4 constants + full role map
      (design §2); matrix unit tests for every role × permission
- [x] 1.2 Register policies in Api; ungated-endpoint architecture
      scan with named allow-list (switch, accept, T2 auth,
      health), proven capable of failing on a synthetic action
- [x] 1.3 Controller role-check scan (permission policies only),
      proven capable of failing

## 2. Schema migration

- [x] 2.1 Additive migration: `RefreshToken.OrganizationId`,
      `Invitation.RevokedUtc` + `InvitedByUserId`,
      `UX_Invitation_Pending` filtered unique index,
      `InvitationTokenIndex` table (design §7–§8)
- [x] 2.2 Regenerate offline migration script; confirm no RLS
      policy changes in the diff

## 3. Invitations (FR-1.3)

- [x] 3.1 Create invitation use case + endpoint: ceiling rule
      (D2), already-member/already-pending 409s, hashed token,
      7-day expiry, delivery seam (D1), audit row same-tx (D4)
- [x] 3.2 List pending, resend (token rotation), revoke
      endpoints; token-index maintenance in same transactions
- [x] 3.3 Accept endpoint: bootstrap lookup + validation order
      (design §3), email-match, single-use, membership insert
      under server-set org context, token pair scoped to org
- [x] 3.4 Negative tests: reuse, expired, revoked, wrong-email
      (unconsumed), Admin-invites-Owner 403, raw token never in
      DB/logs

## 4. Switch + refresh org persistence (FR-1.4, US-1)

- [x] 4.1 `POST /auth/switch-organization`: membership
      re-validation, 403 + denied audit for non-member, fresh
      pair with target claims, refresh rotation recording org
- [x] 4.2 Login/org-create/accept record active org on refresh
      chain (D5); refresh re-validates membership + current
      role, removed member → 401 + chain revoked
- [x] 4.3 Switch DTO single allow-listed exception in T3 DTO
      scan; synthetic second tenant-DTO still fails the scan

## 5. Member management (FR-1.3)

- [x] 5.1 `GET /organizations/current/members` (Admin+) with
      explicit org predicate; caller-in-two-orgs scoping test
- [x] 5.2 Role change (Owner): last-Owner 409, self-demotion
      rule, no-op no-audit, cross-tenant identical 404, audit
- [x] 5.3 Remove member (Owner): last-Owner 409, self-removal
      rule, refresh-chain revocation, cross-tenant 404, audit
- [x] 5.4 `GET /organizations/current` (Viewer+, read-only)

## 6. Audit log (FR-1.6)

- [x] 6.1 `IAuditWriter` + action vocabulary; writes for invite/
      resend/revoke/accept/accept-denied/role-change/remove/
      switch/switch-denied/login-success; same-tx failure
      behaviour per D4 with fault-injection test
- [x] 6.2 `GET /audit-logs` (Admin+): tenant-scoped, action/
      actor/date filters, pagination envelope, newest first
- [x] 6.3 AuditLog-reference architecture scan (writer + read
      use case + EF config only), proven capable of failing

## 7. Bootstrap helper extension (ADR-009)

- [x] 7.1 `FindInvitationByTokenHashAsync` +
      `AcceptInvitationAsync` on `IMembershipBootstrap`; no other
      generalisation; T2 paths unchanged
- [x] 7.2 App-layer test: accept path never writes Membership
      under user-only scope

## 8. Specs, CI-bound tests, docs

- [x] 8.1 Reqnroll US-1 scenarios + invitation lifecycle
      scenarios on SQLite substitute, labelled as such
- [x] 8.2 Testcontainers tests written (CI-only, UNVERIFIED
      locally): accept under RLS BLOCK/FILTER, audit append-only
      grant + cross-tenant invisibility, filtered-index
      rejection, last-Owner concurrent-demotion race, migration
      applies on T1 schema
      (MembershipAccessIntegrationTests, 5 tests, ticked as written)
- [x] 8.3 README/docs: endpoint catalogue additions (invitation
      list/resend/revoke), D1 stub behaviour, staleness window
      (D3), decisions recorded in proposal/design/spec
- [x] 8.4 Full local verification: build 0/0, exact test counts
      per project incl. skips, `openspec validate --all`,
      live health smoke; receipts recorded here
      Receipts 2026-12-20: build 0 warnings/errors; UnitTests
      164/164, Specs 12/12, IntegrationTests 1 passed + 31 skipped
      (DockerUnavailable; 5 new T4 Testcontainers tests CI-only);
      validate --all 5 passed 0 failed (2 pre-existing tenant-context
      long-requirement warnings); live smoke /health/live 200,
      /health/ready 503 naming sqlserver+redis, unauthenticated
      audit-logs/accept/switch 401; invitation token verified absent
      from logs (path redaction enricher).
- [ ] 8.5 Archive change and fold membership-access delta into
      baseline specs — only after user review and CI green
      covering §8.2 (push needs user-supplied transient PAT)
