"""Regression: mcp==2.4.0 streamable_http_client yields (read, write).

CI 51212262628: connect() unpacked 3 values and /generate 500'd.
Fake modules reproduce the real SDK shape without a server.
"""

from __future__ import annotations

import asyncio
import sys
import types
from contextlib import asynccontextmanager

from app.mcp_client import SdkMcpClientFactory


def test_connect_unpacks_two_stream_sdk_shape(monkeypatch):
    httpx2 = types.ModuleType("httpx2")

    class FakeTimeout:
        def __init__(self, seconds):
            self.seconds = seconds

    class FakeAsyncClient:
        def __init__(self, headers=None, timeout=None):
            self.headers = headers
            self.timeout = timeout
            self.closed = False

        async def aclose(self):
            self.closed = True

    httpx2.Timeout = FakeTimeout
    httpx2.AsyncClient = FakeAsyncClient

    mcp = types.ModuleType("mcp")
    client_pkg = types.ModuleType("mcp.client")
    streamable = types.ModuleType("mcp.client.streamable_http")

    @asynccontextmanager
    async def streamable_http_client(url, http_client=None):
        # Real mcp 2.4.0 shape: exactly two streams.
        yield object(), object()

    streamable.streamable_http_client = streamable_http_client

    class FakeClientSession:
        def __init__(self, read, write):
            self.read = read
            self.write = write
            self.initialized = False

        async def __aenter__(self):
            return self

        async def __aexit__(self, *exc):
            return False

        async def initialize(self):
            self.initialized = True

    mcp.ClientSession = FakeClientSession
    monkeypatch.setitem(sys.modules, "httpx2", httpx2)
    monkeypatch.setitem(sys.modules, "mcp", mcp)
    monkeypatch.setitem(sys.modules, "mcp.client", client_pkg)
    monkeypatch.setitem(
        sys.modules, "mcp.client.streamable_http", streamable
    )

    async def run():
        factory = SdkMcpClientFactory("http://mcp.invalid/mcp")
        async with factory.connect("report-token") as session:
            assert session is not None
            assert session._session.initialized

    asyncio.run(run())
