# T4 tasks — roles, invitations, switch, audit

Planning only until user approves proposal + decisions D1–D6.
Order: guards/scans and failing tests first where practical,
then implementation, then CI-bound items written and labelled.

## 1. Permission matrix (FR-1.5)

- [ ] 1.1 Extend `Permissions` with T4 constants + full role map
      (design §2); matrix unit tests for every role × permission
- [ ] 1.2 Register policies in Api; ungated-endpoint architecture
      scan with named allow-list (switch, accept, T2 auth,
      health), proven capable of failing on a synthetic action
- [ ] 1.3 Controller role-check scan (permission policies only),
      proven capable of failing

## 2. Schema migration

- [ ] 2.1 Additive migration: `RefreshToken.OrganizationId`,
      `Invitation.RevokedUtc` + `InvitedByUserId`,
      `UX_Invitation_Pending` filtered unique index,
      `InvitationTokenIndex` table (design §7–§8)
- [ ] 2.2 Regenerate offline migration script; confirm no RLS
      policy changes in the diff

## 3. Invitations (FR-1.3)

- [ ] 3.1 Create invitation use case + endpoint: ceiling rule
      (D2), already-member/already-pending 409s, hashed token,
      7-day expiry, delivery seam (D1), audit row same-tx (D4)
- [ ] 3.2 List pending, resend (token rotation), revoke
      endpoints; token-index maintenance in same transactions
- [ ] 3.3 Accept endpoint: bootstrap lookup + validation order
      (design §3), email-match, single-use, membership insert
      under server-set org context, token pair scoped to org
- [ ] 3.4 Negative tests: reuse, expired, revoked, wrong-email
      (unconsumed), Admin-invites-Owner 403, raw token never in
      DB/logs

## 4. Switch + refresh org persistence (FR-1.4, US-1)

- [ ] 4.1 `POST /auth/switch-organization`: membership
      re-validation, 403 + denied audit for non-member, fresh
      pair with target claims, refresh rotation recording org
- [ ] 4.2 Login/org-create/accept record active org on refresh
      chain (D5); refresh re-validates membership + current
      role, removed member → 401 + chain revoked
- [ ] 4.3 Switch DTO single allow-listed exception in T3 DTO
      scan; synthetic second tenant-DTO still fails the scan

## 5. Member management (FR-1.3)

- [ ] 5.1 `GET /organizations/current/members` (Admin+) with
      explicit org predicate; caller-in-two-orgs scoping test
- [ ] 5.2 Role change (Owner): last-Owner 409, self-demotion
      rule, no-op no-audit, cross-tenant identical 404, audit
- [ ] 5.3 Remove member (Owner): last-Owner 409, self-removal
      rule, refresh-chain revocation, cross-tenant 404, audit
- [ ] 5.4 `GET /organizations/current` (Viewer+, read-only)

## 6. Audit log (FR-1.6)

- [ ] 6.1 `IAuditWriter` + action vocabulary; writes for invite/
      resend/revoke/accept/accept-denied/role-change/remove/
      switch/switch-denied/login-success; same-tx failure
      behaviour per D4 with fault-injection test
- [ ] 6.2 `GET /audit-logs` (Admin+): tenant-scoped, action/
      actor/date filters, pagination envelope, newest first
- [ ] 6.3 AuditLog-reference architecture scan (writer + read
      use case + EF config only), proven capable of failing

## 7. Bootstrap helper extension (ADR-009)

- [ ] 7.1 `FindInvitationByTokenHashAsync` +
      `AcceptInvitationAsync` on `IMembershipBootstrap`; no other
      generalisation; T2 paths unchanged
- [ ] 7.2 App-layer test: accept path never writes Membership
      under user-only scope

## 8. Specs, CI-bound tests, docs

- [ ] 8.1 Reqnroll US-1 scenarios + invitation lifecycle
      scenarios on SQLite substitute, labelled as such
- [ ] 8.2 Testcontainers tests written (CI-only, UNVERIFIED
      locally): accept under RLS BLOCK/FILTER, audit append-only
      grant + cross-tenant invisibility, filtered-index
      rejection, last-Owner concurrent-demotion race, migration
      applies on T1 schema
- [ ] 8.3 README/docs: endpoint catalogue additions (invitation
      list/resend/revoke), D1 stub behaviour, staleness window
      (D3), decisions recorded in proposal/design/spec
- [ ] 8.4 Full local verification: build 0/0, exact test counts
      per project incl. skips, `openspec validate --all`,
      live health smoke; receipts recorded here
- [ ] 8.5 Archive change and fold membership-access delta into
      baseline specs — only after user review and CI green
      covering §8.2 (push needs user-supplied transient PAT)
