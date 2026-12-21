"""Generation loop: tool planning, caps, validator, one repair.

All state is local to one generate() call — concurrent reports share
nothing mutable (SEC-12).
"""

from __future__ import annotations

import asyncio
import json
import logging
import time
from dataclasses import dataclass, field

from .config import Settings
from .llm import LlmClient
from .mcp_client import McpAuthError, McpClientFactory, McpTransportError
from .prompt import PROMPT_VERSION, SYSTEM_PROMPT
from .validator import CITATION_RE, validate_draft

logger = logging.getLogger("adpilot.ai")


@dataclass(frozen=True)
class GenerateRequest:
    report_id: str
    prompt: str
    date_from: str
    date_to: str
    report_token: str
    correlation_id: str = ""


@dataclass
class GenerateResult:
    status: str  # Completed | Failed
    content_markdown: str | None
    citations: list[dict]
    tool_calls: list[dict]
    model_name: str
    prompt_version: str = PROMPT_VERSION
    violations: list[dict] = field(default_factory=list)
    failure_reason: str | None = None

    def as_dict(self) -> dict:
        return {
            "status": self.status,
            "contentMarkdown": self.content_markdown,
            "citations": self.citations,
            "toolCalls": self.tool_calls,
            "modelName": self.model_name,
            "promptVersion": self.prompt_version,
            "violations": self.violations,
            "failureReason": self.failure_reason,
        }


class ReportGenerator:
    def __init__(
        self,
        settings: Settings,
        llm: LlmClient,
        mcp_factory: McpClientFactory,
    ):
        self._settings = settings
        self._llm = llm
        self._mcp_factory = mcp_factory

    async def generate(self, request: GenerateRequest) -> GenerateResult:
        deadline = time.monotonic() + self._settings.total_deadline_seconds
        tool_log: list[dict] = []
        envelopes: dict[int, dict] = {}
        tool_names: dict[int, str] = {}

        def failed(reason: str, violations: list[dict] | None = None):
            return GenerateResult(
                status="Failed",
                content_markdown=None,
                citations=[],
                tool_calls=tool_log,
                model_name=self._llm.model_name,
                violations=violations or [],
                failure_reason=reason,
            )

        try:
            async with self._mcp_factory.connect(request.report_token) as mcp:
                tools = await asyncio.wait_for(
                    mcp.list_tools(), self._settings.mcp_timeout_seconds
                )
                llm_tools = [t.as_llm_tool() for t in tools]
                messages: list[dict] = [
                    {"role": "system", "content": SYSTEM_PROMPT},
                    {
                        "role": "user",
                        "content": (
                            f"{request.prompt}\n"
                            f"Date range: {request.date_from} to "
                            f"{request.date_to}."
                        ),
                    },
                ]
                usage = 0
                repairs = 0
                while True:
                    if time.monotonic() > deadline:
                        return failed("generation deadline exceeded")
                    try:
                        response = await asyncio.wait_for(
                            self._llm.complete(messages, llm_tools),
                            self._settings.llm_timeout_seconds,
                        )
                    except TimeoutError:
                        return failed("LLM call timed out")
                    usage += response.usage_tokens
                    if usage > self._settings.token_budget:
                        return failed("token budget exceeded")

                    if response.tool_calls:
                        messages.append(
                            {
                                "role": "assistant",
                                "content": None,
                                "tool_calls": [
                                    {
                                        "id": c.id or f"call-{len(tool_log) + i + 1}",
                                        "type": "function",
                                        "function": {
                                            "name": c.name,
                                            "arguments": json.dumps(c.arguments),
                                        },
                                    }
                                    for i, c in enumerate(response.tool_calls)
                                ],
                            }
                        )
                        for call in response.tool_calls:
                            if len(tool_log) >= self._settings.max_tool_calls:
                                # SEC-9: ninth call refused, never dispatched.
                                return failed(
                                    f"tool call cap of "
                                    f"{self._settings.max_tool_calls} exceeded; "
                                    f"ninth call refused"
                                )
                            envelope, entry = await self._execute(
                                mcp, call.name, call.arguments
                            )
                            tool_log.append(entry)
                            call_id = envelope.get("toolCallId")
                            if call_id is not None:
                                envelopes[int(call_id)] = envelope
                                tool_names[int(call_id)] = call.name
                            messages.append(
                                {
                                    "role": "tool",
                                    "tool_call_id": call.id or call.name,
                                    "name": call.name,
                                    "content": json.dumps(envelope),
                                }
                            )
                        continue

                    draft = response.text or ""
                    violations = validate_draft(draft, envelopes)
                    if not violations:
                        citations = [
                            {
                                "toolCallId": str(cid),
                                "toolName": tool_names.get(cid, ""),
                            }
                            for cid in sorted(
                                {int(c) for c in CITATION_RE.findall(draft)}
                            )
                        ]
                        logger.info(
                            "report generated reportId=%s correlationId=%s "
                            "toolCalls=%d",
                            request.report_id,
                            request.correlation_id,
                            len(tool_log),
                        )
                        return GenerateResult(
                            status="Completed",
                            content_markdown=draft,
                            citations=citations,
                            tool_calls=tool_log,
                            model_name=self._llm.model_name,
                        )
                    if repairs >= 1:
                        return failed(
                            "numeric validation failed after one repair",
                            [v.as_dict() for v in violations],
                        )
                    repairs += 1
                    messages.append({"role": "assistant", "content": draft})
                    messages.append(
                        {
                            "role": "user",
                            "content": (
                                "VALIDATION VIOLATIONS — regenerate the "
                                "report fixing exactly these unsupported "
                                "figures; cite only tool results:\n"
                                + json.dumps(
                                    [v.as_dict() for v in violations]
                                )
                            ),
                        }
                    )
        except McpAuthError:
            return failed("MCP rejected the report token (401)")
        except McpTransportError as exc:
            return failed(str(exc))
        except TimeoutError:
            return failed("MCP call timed out")

    async def _execute(self, mcp, name: str, arguments: dict):
        started = time.monotonic()
        try:
            try:
                envelope = await asyncio.wait_for(
                    mcp.call_tool(name, arguments),
                    self._settings.mcp_timeout_seconds,
                )
            except McpTransportError:
                # One transport retry on idempotent reads only.
                envelope = await asyncio.wait_for(
                    mcp.call_tool(name, arguments),
                    self._settings.mcp_timeout_seconds,
                )
        except McpAuthError:
            raise
        latency_ms = int((time.monotonic() - started) * 1000)
        is_error = bool(envelope.get("error"))
        entry = {
            "toolCallId": str(envelope.get("toolCallId", "")),
            "toolName": name,
            "arguments": arguments,
            "rowCount": envelope.get("rowCount"),
            "latencyMs": latency_ms,
            "outcome": "error" if is_error else "success",
        }
        return envelope, entry
