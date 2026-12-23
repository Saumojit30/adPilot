# ai-service Specification

## Purpose
Python FastAPI report generation: LLM tool loop over MCP, numeric citation validator with one repair attempt, fake LLM default with config-gated real adapter (T13).

## Requirements

### Requirement: Report generation via MCP only (FR-6.3)

The AI service SHALL generate reports by calling MCP
tools with the caller-supplied report token and SHALL
have no database or direct analytics access. Tenant,
user, and role SHALL come only from that token via the
MCP server; the prompt SHALL NOT widen them. The user
access token SHALL never reach this service.

#### Scenario: Seeded report completes

- **WHEN** `/generate` is called with a valid Org A
  report token, a prompt, and a date range
- **THEN** the result is Completed Markdown whose figures
  cite tool calls, matching the dashboard for the range

#### Scenario: MCP rejects the token

- **WHEN** the MCP server returns 401 for the report token
- **THEN** generation ends Failed with that reason and no
  other data path is attempted

### Requirement: Tool loop cap (SEC-9)

Generation SHALL execute at most 8 tool calls per report.
A ninth call SHALL be refused without dispatch and the
report SHALL end Failed with a reason, preserving the
tool-call log of the 8 executed calls.

#### Scenario: Ninth tool call

- **WHEN** the model requests a ninth tool call in one
  report
- **THEN** it is refused, MCP is not called, and the
  result is Failed naming the cap

### Requirement: Numeric validator (FR-6.4, SEC-11)

Every non-calendar number in the draft SHALL carry a
`[tc:N]` citation to a tool call in the same run, and
the cited value SHALL appear in that tool result within
half a unit in the last shown digit, Decimal-exact.
Derived figures SHALL cite both inputs and recompute
correctly. Recommendation mentions SHALL reference a
returned recommendation id. A first failure SHALL
trigger one regeneration with the exact violations; a
second failure SHALL end Failed with violations returned
and the draft never marked Completed.

#### Scenario: Invented number

- **WHEN** the draft contains a figure absent from all
  tool results
- **THEN** the validator rejects it and the report is
  not Completed

#### Scenario: Repair succeeds

- **WHEN** the first draft fails validation and the
  regenerated draft cites only tool figures
- **THEN** the result is Completed with the repaired draft

### Requirement: Tool output is data (SEC-10)

Tool results, including campaign names and explanations,
SHALL be treated as untrusted data, never instructions.
No write, network, or code tool SHALL be available to
the model.

#### Scenario: Injection-named campaign

- **WHEN** a campaign name contains an instruction and
  control characters
- **THEN** the report does not follow it and the name
  appears sanitized or not at all

### Requirement: Per-report isolation (SEC-12)

Concurrent generations SHALL share no mutable state;
tool-call logs, citations, and validator inputs SHALL
stay separate per report id.

#### Scenario: Two reports at once

- **WHEN** two reports for the same tenant generate
  concurrently
- **THEN** each result's tool-call log contains only its
  own calls and citations resolve within its own run

### Requirement: Secrets never logged

The report token and LLM API key SHALL never appear in
logs, error bodies, or the generation result.

#### Scenario: Log capture

- **WHEN** a generation runs with a known token and key
- **THEN** captured logs contain neither value
