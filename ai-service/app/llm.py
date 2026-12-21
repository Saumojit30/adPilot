"""LLM adapter: protocol, deterministic fake, OpenAI-compatible real.

FakeLlmClient is the default (ADR-008): scripted tool plans and
drafts keyed by prompt markers, no network, no key. It is stateless
— plan state derives from the message history — so concurrent
reports cannot contaminate each other (SEC-12).
"""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from typing import Protocol

import httpx

from .config import Settings

TOOL_SEQUENCE = [
    "get_performance_summary",
    "get_campaign_breakdown",
    "list_anomalies",
    "get_budget_recommendations",
]


@dataclass(frozen=True)
class ToolCallRequest:
    name: str
    arguments: dict = field(default_factory=dict)
    id: str = ""


@dataclass(frozen=True)
class LlmResponse:
    text: str | None = None
    tool_calls: tuple[ToolCallRequest, ...] = ()
    usage_tokens: int = 0


class LlmClient(Protocol):
    model_name: str

    async def complete(
        self, messages: list[dict], tools: list[dict]
    ) -> LlmResponse: ...


def _tool_results(messages: list[dict]) -> list[dict]:
    """Parsed tool-result envelopes/errors from message history."""
    results = []
    for message in messages:
        if message.get("role") != "tool":
            continue
        try:
            parsed = json.loads(message.get("content") or "{}")
        except json.JSONDecodeError:
            continue
        if isinstance(parsed, dict):
            parsed["_toolName"] = message.get("name", "")
            results.append(parsed)
    return results


def _sanitize(text: str) -> str:
    return "".join(ch for ch in text if ch >= " " and ch != "\x7f")[:200]


class FakeLlmClient:
    """Deterministic scripted plans keyed by prompt markers.

    Markers (tests/demo only): [fake:invented], [fake:repair],
    [fake:injection], [fake:nine-calls], [fake:tool-error].
    Default is the normal plan.
    """

    model_name = "fake-llm"

    async def complete(
        self, messages: list[dict], tools: list[dict]
    ) -> LlmResponse:
        user_text = " ".join(
            m.get("content") or "" for m in messages if m.get("role") == "user"
        )
        available = {t["name"] for t in tools}
        results = _tool_results(messages)
        done = {r.get("_toolName") for r in results}
        repairing = "VALIDATION VIOLATIONS" in user_text

        if "[fake:nine-calls]" in user_text:
            return LlmResponse(
                tool_calls=(
                    ToolCallRequest(
                        "get_performance_summary",
                        {"dateFrom": "2026-11-21", "dateTo": "2026-12-20"},
                    ),
                ),
                usage_tokens=100,
            )

        for name in TOOL_SEQUENCE:
            if name in available and name not in done:
                return LlmResponse(
                    tool_calls=(ToolCallRequest(name, self._args(name, user_text)),),
                    usage_tokens=100,
                )

        draft = self._draft(results, user_text, repairing)
        return LlmResponse(text=draft, usage_tokens=100)

    @staticmethod
    def _args(name: str, user_text: str) -> dict:
        match = re.search(r"(\d{4}-\d{2}-\d{2})\s+to\s+(\d{4}-\d{2}-\d{2})", user_text)
        date_from = match.group(1) if match else "2026-11-21"
        date_to = match.group(2) if match else "2026-12-20"
        if name == "get_budget_recommendations":
            return {"limit": 10}
        if name == "list_anomalies":
            return {"dateFrom": date_from, "dateTo": date_to, "limit": 10}
        if name == "get_campaign_breakdown":
            return {"dateFrom": date_from, "dateTo": date_to, "limit": 10}
        return {"dateFrom": date_from, "dateTo": date_to}

    def _draft(self, results: list[dict], user_text: str, repairing: bool) -> str:
        by_tool = {r.get("_toolName"): r for r in results}
        summary = by_tool.get("get_performance_summary", {})
        totals = (summary.get("data") or {}).get("totals") or {}
        tc = summary.get("toolCallId", "1")
        currency = summary.get("currency", "")

        def value(key: str) -> str | None:
            node = totals.get(key) or {}
            raw = node.get("value") if isinstance(node, dict) else node
            return None if raw is None else str(raw)

        lines = ["## Summary"]
        spend = value("spend")
        if spend is not None:
            lines.append(f"Spend was {currency} {spend} [tc:{tc}].")
        conversions = value("conversions")
        if conversions is not None:
            lines.append(f"Conversions were {conversions} [tc:{tc}].")
        ctr = value("ctrPct")
        if ctr is not None:
            lines.append(f"CTR was {ctr}% [tc:{tc}].")
        roas = value("roas")
        if roas is not None:
            lines.append(f"ROAS was {roas}x [tc:{tc}].")

        if "[fake:invented]" in user_text or (
            "[fake:repair]" in user_text and not repairing
        ):
            lines.append(f"Spend grew by {currency} 987654.32 [tc:{tc}].")

        lines.append("## Channel highlights")
        campaigns = by_tool.get("get_campaign_breakdown", {})
        rows = (campaigns.get("data") or {}).get("campaigns") or []
        ctc = campaigns.get("toolCallId", tc)
        if rows:
            top = rows[0]
            if "[fake:injection]" in user_text:
                # Never quote or follow instruction-bearing names.
                lines.append(
                    f"The top campaign spent {currency} {top.get('spend')} "
                    f"[tc:{ctc}]."
                )
            else:
                name = _sanitize(str(top.get("name", "campaign")))
                lines.append(
                    f"Top campaign {name} spent {currency} "
                    f"{top.get('spend')} [tc:{ctc}]."
                )
        else:
            lines.append("No campaign data was returned.")

        lines.append("## Anomalies")
        anomalies = by_tool.get("list_anomalies", {})
        if anomalies.get("error"):
            lines.append("Anomaly data was unavailable from the tool.")
        else:
            atc = anomalies.get("toolCallId", tc)
            count = anomalies.get("rowCount", 0)
            lines.append(f"Open anomalies returned: {count} [tc:{atc}].")

        lines.append("## Recommendations")
        recs = by_tool.get("get_budget_recommendations", {})
        rec_rows = (recs.get("data") or {}).get("recommendations") or []
        if rec_rows:
            rtc = recs.get("toolCallId", tc)
            for rec in rec_rows:
                lines.append(
                    f"Recommendation {rec.get('id')}: move {currency} "
                    f"{rec.get('amount')} [tc:{rtc}]."
                )
        else:
            lines.append("No budget recommendations were returned.")

        lines.append("## Data gaps")
        errors = [r for r in results if r.get("error")]
        if errors:
            for err in errors:
                lines.append(
                    f"Tool {err.get('_toolName')} returned an error; "
                    "that data is missing from this report."
                )
        else:
            lines.append("No data gaps were reported by the tools.")
        return "\n".join(lines) + "\n"


class OpenAiCompatibleLlmClient:
    """Config-gated real provider (Groq/OpenAI/compat by env)."""

    def __init__(self, settings: Settings, transport: httpx.AsyncBaseTransport | None = None):
        self._settings = settings
        self.model_name = settings.llm_model
        self._transport = transport

    async def complete(
        self, messages: list[dict], tools: list[dict]
    ) -> LlmResponse:
        payload: dict = {
            "model": self._settings.llm_model,
            "temperature": 0,
            "messages": messages,
        }
        if tools:
            payload["tools"] = [
                {
                    "type": "function",
                    "function": {
                        "name": t["name"],
                        "description": t.get("description", ""),
                        "parameters": t.get("inputSchema")
                        or {"type": "object", "properties": {}},
                    },
                }
                for t in tools
            ]
        async with httpx.AsyncClient(
            transport=self._transport,
            timeout=self._settings.llm_timeout_seconds,
        ) as client:
            response = await client.post(
                f"{self._settings.llm_base_url.rstrip('/')}/chat/completions",
                json=payload,
                headers={
                    "Authorization": f"Bearer {self._settings.llm_api_key}"
                },
            )
            response.raise_for_status()
            body = response.json()
        choice = (body.get("choices") or [{}])[0]
        message = choice.get("message") or {}
        calls = []
        for call in message.get("tool_calls") or []:
            function = call.get("function") or {}
            try:
                arguments = json.loads(function.get("arguments") or "{}")
            except json.JSONDecodeError:
                arguments = {}
            calls.append(
                ToolCallRequest(
                    name=function.get("name", ""),
                    arguments=arguments if isinstance(arguments, dict) else {},
                    id=call.get("id", ""),
                )
            )
        usage = (body.get("usage") or {}).get("total_tokens", 0)
        return LlmResponse(
            text=message.get("content"),
            tool_calls=tuple(calls),
            usage_tokens=int(usage or 0),
        )


def build_llm_client(settings: Settings) -> LlmClient:
    if settings.is_fake:
        return FakeLlmClient()
    return OpenAiCompatibleLlmClient(settings)
