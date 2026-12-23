# web-shell Specification

## Purpose
Vue 3 application shell: session handling with memory-only access token, route guards, organization switcher, permission-driven navigation, and nginx same-origin serving (T8).

## Requirements

### Requirement: Login, register and session lifecycle (FR-1.1)

The web app SHALL provide login and register pages against
`/auth/login` and `/auth/register`, keep the access token in
memory only, refresh single-flight with queued 401s retried
once, and clear all local state on logout or refresh failure.

#### Scenario: Parallel expiry does not revoke the chain

- **WHEN** several requests 401 at access-token expiry
- **THEN** exactly one refresh call is made, each request
  retries once with the new token, and the session survives

#### Scenario: Rate-limited login

- **WHEN** login returns 429 `auth.rate_limited`
- **THEN** the form shows a wait message and no credential
  hint is displayed

### Requirement: Organization switching (FR-1.4, US-1)

The shell SHALL list the user's memberships, switch via
`POST /auth/switch-organization`, replace the token pair,
purge org-scoped client state, and render only the new
organization's data. No request other than switch SHALL carry
a tenant identifier from the client.

#### Scenario: Switch shows only the new org

- **WHEN** a user in Orgs A and B switches to Org B
- **THEN** header, nav and page data reflect Org B only, with
  no Org A state surviving the switch

#### Scenario: No-organization user

- **WHEN** an authenticated user has zero memberships
- **THEN** tenant pages are unreachable and the create-
  organization flow is offered instead

### Requirement: Route guards and permission-aware nav (FR-1.5)

Routes SHALL be guarded by session state (guest-only,
authenticated, authenticated-with-org). Navigation SHALL
render by permission; hiding is UX only and every permission
remains enforced server-side.

#### Scenario: Viewer sees no admin affordances

- **WHEN** a Viewer opens the shell
- **THEN** connect/invite/member actions are absent from the
  UI and the API still rejects them if called directly

### Requirement: Problem-details error rendering

API errors SHALL render from RFC 9457 problem details: field
errors beside their inputs, generic invalid-credentials text
unchanged, correlation id available in error states. Tokens
and passwords SHALL never appear in logs or URLs.

#### Scenario: Validation failure

- **WHEN** register returns 400 `validation.failed` with
  field errors
- **THEN** each error renders beside its field and no
  password value is echoed back

### Requirement: Same-origin serving

The browser SHALL call the API same-origin under `/api/v1` in
dev (Vite proxy) and production (nginx reverse proxy). No
CORS policy SHALL be added to the Api for the web app.

#### Scenario: Compose stack serves shell and API

- **WHEN** the compose stack is up
- **THEN** the web service serves the shell and proxies
  `/api/v1/health/live` successfully
