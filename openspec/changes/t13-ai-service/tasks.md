# T13 tasks — AI service

## 1. Scaffold

- [x] 1.1 `ai-service/` layout: FastAPI app, config from
  env (fail-fast on real provider without key), structured
  JSON logs with correlation id, `/health/live`
- [x] 1.2 Pinned `requirements.txt` (Python 3.12),
  Dockerfile (slim, non-root, uvicorn), compose service +
  `.env.example` LLM/MCP vars, CI `ai` job (pytest)

## 2. MCP client

- [x] 2.1 Streamable-HTTP client with report-token bearer;
  list role-filtered tools; call + record envelopes by
  `toolCallId`; timeouts; one transport retry on reads
- [x] 2.2 Structured tool errors fed back as data; MCP 401
  fails report with reason; token never logged/echoed

## 3. LLM adapter + prompt

- [x] 3.1 `LlmClient` protocol + `FakeLlmClient` scripted
  plans (normal, invented number, injection, 9-call,
  tool-error); model name `fake-llm`
- [x] 3.2 Real provider adapter (OpenAI-compatible,
  config-gated, temperature 0, usage accounting);
  token budget enforcement
- [x] 3.3 Prompt `report-v1`: fixed sections, `[tc:N]`
  citations, derived-figure rule, tool output untrusted,
  Data gaps for missing data

## 4. Generation loop

- [x] 4.1 `POST /generate` request validation + result
  envelope (Completed/Failed, citations, tool-call log,
  modelName, promptVersion, violations)
- [x] 4.2 Tool loop: max 8 calls, 9th refused → Failed
  (SEC-9); deadline/timeouts; per-report isolation with
  no shared mutable state (SEC-12)

## 5. Numeric validator

- [x] 5.1 Decimal extraction (grouped/currency/percent/
  multiplier), calendar exemptions, citation requirement
- [x] 5.2 Cited-value tolerance check, derived-figure
  recomputation, recommendation-id check; structured
  violations
- [x] 5.3 One repair regeneration with violations; second
  failure → Failed, draft withheld (SEC-11)

## 6. Security tests

- [x] 6.1 SEC-9 ninth call refused; SEC-10 injection name
  not followed; SEC-11 invented number rejected;
  SEC-12 concurrent reports' logs separate
- [x] 6.2 Token/key absence in logs; tenant cannot be
  widened by prompt; no DB/network tools reachable

## 7. Verification

- [x] 7.1 pytest green (validator matrix, loop, fake MCP);
  CI `ai` job wired; compose-smoke generate step with
  fake LLM against seeded stack
- [x] 7.2 README status/roadmap; decisions RESOLVED in
  proposal/design; `openspec validate --all` green
- [ ] 7.3 Archive after CI green + user review
