"""MCP client: streamable HTTP with the report token as bearer.

The user access token never reaches this service; the report token
is used only as the MCP bearer and never logged or echoed.
"""

from __future__ import annotations

import json
from contextlib import asynccontextmanager
from dataclasses import dataclass
from typing import AsyncIterator, Protocol


class McpAuthError(Exception):
    """MCP rejected the report token (401). Fails the report."""


class McpTransportError(Exception):
    """Transport-level failure; one retry is allowed on reads."""


@dataclass(frozen=True)
class ToolDef:
    name: str
    description: str
    input_schema: dict

    def as_llm_tool(self) -> dict:
        return {
            "name": self.name,
            "description": self.description,
            "inputSchema": self.input_schema,
        }


class McpSession(Protocol):
    async def list_tools(self) -> list[ToolDef]: ...

    async def call_tool(self, name: str, arguments: dict) -> dict:
        """Return the result envelope, or {"error": {...}} structured."""
        ...


class McpClientFactory(Protocol):
    def connect(self, report_token: str): ...


def _is_auth_failure(exc: BaseException) -> bool:
    seen: set[int] = set()
    stack: list[BaseException] = [exc]
    while stack:
        current = stack.pop()
        if id(current) in seen:
            continue
        seen.add(id(current))
        status = getattr(current, "status_code", None) or getattr(
            getattr(current, "response", None), "status_code", None
        )
        if status == 401:
            return True
        if "401" in str(current) and "unauthor" in str(current).lower():
            return True
        stack.extend(
            e
            for e in (
                getattr(current, "__cause__", None),
                getattr(current, "__context__", None),
            )
            if e is not None
        )
        if isinstance(current, BaseExceptionGroup):
            stack.extend(current.exceptions)
    return False


class SdkMcpSession:
    def __init__(self, session):
        self._session = session

    async def list_tools(self) -> list[ToolDef]:
        try:
            result = await self._session.list_tools()
        except Exception as exc:  # noqa: BLE001 - classified below
            if _is_auth_failure(exc):
                raise McpAuthError("MCP rejected the report token") from None
            raise McpTransportError("MCP tools/list failed") from None
        return [
            ToolDef(
                name=tool.name,
                description=tool.description or "",
                input_schema=tool.input_schema or {"type": "object"},
            )
            for tool in result.tools
        ]

    async def call_tool(self, name: str, arguments: dict) -> dict:
        try:
            result = await self._session.call_tool(name, arguments)
        except Exception as exc:  # noqa: BLE001 - classified below
            if _is_auth_failure(exc):
                raise McpAuthError("MCP rejected the report token") from None
            raise McpTransportError(f"MCP call {name} failed") from None
        structured = getattr(result, "structured_content", None)
        if isinstance(structured, dict) and structured:
            return structured
        texts = [
            getattr(item, "text", "")
            for item in (getattr(result, "content", None) or [])
        ]
        for text in texts:
            try:
                parsed = json.loads(text)
            except (json.JSONDecodeError, TypeError):
                continue
            if isinstance(parsed, dict):
                return parsed
        if getattr(result, "is_error", False):
            return {
                "error": {
                    "code": "mcp.tool_error",
                    "message": " ".join(t for t in texts if t)[:200]
                    or "tool returned an error",
                }
            }
        return {"error": {"code": "mcp.empty_result", "message": "empty tool result"}}


class SdkMcpClientFactory:
    """Official Python MCP client over streamable HTTP."""

    def __init__(self, base_url: str, timeout_seconds: float = 15.0):
        self._base_url = base_url
        self._timeout = timeout_seconds

    @asynccontextmanager
    async def connect(
        self, report_token: str
    ) -> AsyncIterator[McpSession]:
        import httpx2
        from mcp import ClientSession
        from mcp.client.streamable_http import streamable_http_client

        http_client = httpx2.AsyncClient(
            headers={"Authorization": f"Bearer {report_token}"},
            timeout=httpx2.Timeout(self._timeout),
        )
        try:
            async with streamable_http_client(
                self._base_url, http_client=http_client
            ) as (read, write):  # mcp 2.4.0 yields 2 streams
                async with ClientSession(read, write) as session:
                    try:
                        await session.initialize()
                    except Exception as exc:  # noqa: BLE001
                        if _is_auth_failure(exc):
                            raise McpAuthError(
                                "MCP rejected the report token"
                            ) from None
                        raise McpTransportError(
                            "MCP initialize failed"
                        ) from None
                    yield SdkMcpSession(session)
        finally:
            await http_client.aclose()
