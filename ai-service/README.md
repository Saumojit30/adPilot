# AdPilot AI service (T13)

Python 3.12 FastAPI service: MCP client (report-token bearer),
LLM adapter (deterministic fake by default; OpenAI-compatible real
provider config-gated), and a Decimal-exact numeric validator —
every figure in a generated report must cite a tool result
(`[tc:N]`) or the report fails after one repair regeneration.

```bash
python3 -m venv .venv && .venv/bin/pip install -r requirements-dev.txt
.venv/bin/python -m pytest tests -q
MCP_BASE_URL=http://localhost:5100/mcp .venv/bin/uvicorn app.main:app --port 8000
```

Env: `MCP_BASE_URL`, `LLM_PROVIDER` (`fake` default |
`openai-compatible`), `LLM_API_KEY`, `LLM_MODEL`, `LLM_BASE_URL`.
No database access; tenant/role come only from the report token
via the MCP server. Saving reports is T14.
