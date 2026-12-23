# reports Specification

## Purpose
Async report queue (mint-at-claim token in Worker), reports API with Markdown export, and reports UI with sanitized rendering and citations (T14).

## Requirements

### Requirement: Queue a report
The system SHALL accept `POST /api/v1/reports` from
Analyst+ (`reports.generate`) with prompt and date
range, persist a Queued report scoped to the token's
organization, audit the request in the same
transaction, and return 202 with the report id.
Tenant, role, and requester SHALL come from the
verified token, never the body.

#### Scenario: Analyst queues a report
- **WHEN** an Analyst posts a prompt with a valid range
- **THEN** the response is 202 Queued and the report
  appears in the organization's history

#### Scenario: Viewer cannot generate
- **WHEN** a Viewer posts to /reports
- **THEN** the API returns 403 and no report is created

### Requirement: Generation executes tenant-bound
The Worker SHALL claim Queued reports exactly once,
mint a 10-minute report token at claim time with the
requester's current role, call the AI service, and
persist the outcome atomically. The user JWT SHALL
never be forwarded; the report token SHALL never
appear in responses, logs, or audit rows.

#### Scenario: Completed report carries citations
- **WHEN** generation succeeds
- **THEN** the report is Completed with content,
  citations, model and prompt versions, and a
  tool-call log whose sequences match the citations

#### Scenario: Validator rejection fails closed
- **WHEN** the AI service returns Failed with violations
- **THEN** the report is Failed with reason and
  violations, and no content is presented as completed

#### Scenario: Removed requester
- **WHEN** the requester is no longer a member at claim
- **THEN** the report fails closed without minting a token

### Requirement: Read and export reports
Viewer+ (`reports.read`) SHALL list and read the
organization's reports and export Completed reports
as Markdown verbatim. Another tenant's report id
SHALL return an identical 404. The tool-call log
SHALL require Analyst+.

#### Scenario: Cross-tenant invisibility
- **WHEN** a user requests another organization's report
- **THEN** the response is 404, indistinguishable from
  a nonexistent id

#### Scenario: Export
- **WHEN** a Viewer exports a Completed report as md
- **THEN** the markdown matches the stored content
  verbatim with its citations

### Requirement: Safe rendering
The UI SHALL render report markdown only after
sanitization with an allowlist; scripts, event
handlers, and unsafe links SHALL be inert, and
figures SHALL render verbatim without numeric
reformatting.

#### Scenario: Hostile campaign name
- **WHEN** report content contains script or
  event-handler markup
- **THEN** it renders as inert text with no execution
