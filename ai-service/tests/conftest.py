"""Fake MCP session/factory with T12-shaped envelopes."""

from __future__ import annotations

import asyncio
import copy
from contextlib import asynccontextmanager

import pytest

from app.config import Settings
from app.mcp_client import McpAuthError, ToolDef

TOOLS = [
    ToolDef("get_performance_summary", "summary", {"type": "object"}),
    ToolDef("get_campaign_breakdown", "campaigns", {"type": "object"}),
    ToolDef("list_anomalies", "anomalies", {"type": "object"}),
    ToolDef("get_budget_recommendations", "recs", {"type": "object"}),
]


def envelope(call_id: int, data: dict, row_count: int = 1) -> dict:
    return {
        "toolCallId": str(call_id),
        "asOfUtc": "2026-12-21T00:00:00Z",
        "currency": "INR",
        "range": {"from": "2026-11-21", "to": "2026-12-20"},
        "rowCount": row_count,
        "truncated": False,
        "data": data,
    }


def summary_data(spend: str = "123767.12") -> dict:
    def change(value):
        return {"value": value, "previousValue": None, "changePct": None}

    return {
        "totals": {
            "spend": change(spend),
            "impressions": change("100000"),
            "clicks": change("2500"),
            "conversions": change("320"),
            "revenue": change("450000.00"),
            "ctrPct": change("2.50"),
            "cpc": change("49.51"),
            "cpm": change("1237.67"),
            "cvrPct": change("12.80"),
            "cpa": change("386.77"),
            "roas": change("3.64"),
        },
        "byChannel": [],
        "lastSyncUtc": "2026-12-21T00:00:00Z",
        "isStale": False,
    }


class FakeMcpSession:
    def __init__(self, factory: "FakeMcpFactory"):
        self._factory = factory

    async def list_tools(self):
        if self._factory.auth_fails:
            raise McpAuthError("MCP rejected the report token")
        return list(TOOLS)

    async def call_tool(self, name: str, arguments: dict) -> dict:
        factory = self._factory
        if factory.delay:
            await asyncio.sleep(factory.delay)
        factory.calls.append((name, copy.deepcopy(arguments)))
        factory.sequence += 1
        call_id = factory.sequence
        if name in factory.error_tools:
            return {
                "toolCallId": str(call_id),
                "error": {"code": "mcp.tool_error", "message": "boom"},
            }
        if name == "get_performance_summary":
            return envelope(call_id, summary_data(factory.spend))
        if name == "get_campaign_breakdown":
            return envelope(
                call_id,
                {
                    "campaigns": [
                        {
                            "id": "11111111-1111-1111-1111-111111111111",
                            "name": factory.campaign_name,
                            "channel": "google",
                            "spend": "60000.00",
                            "conversions": "180",
                        }
                    ]
                },
            )
        if name == "list_anomalies":
            return envelope(call_id, {"anomalies": []}, row_count=0)
        if name == "get_budget_recommendations":
            return envelope(
                call_id,
                {"recommendations": factory.recommendations},
                row_count=len(factory.recommendations),
            )
        return {"error": {"code": "mcp.unknown_tool", "message": name}}


class FakeMcpFactory:
    def __init__(self, **kwargs):
        self.spend = kwargs.get("spend", "123767.12")
        self.campaign_name = kwargs.get("campaign_name", "Brand Search")
        self.recommendations = kwargs.get("recommendations", [])
        self.error_tools = kwargs.get("error_tools", set())
        self.auth_fails = kwargs.get("auth_fails", False)
        self.delay = kwargs.get("delay", 0)
        self.calls: list = []
        self.sequence = 0
        self.tokens: list[str] = []

    @asynccontextmanager
    async def connect(self, report_token: str):
        self.tokens.append(report_token)
        yield FakeMcpSession(self)


@pytest.fixture
def settings() -> Settings:
    return Settings(mcp_base_url="http://mcp.test/mcp")
