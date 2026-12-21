#!/usr/bin/env python3
"""T12 compose-smoke MCP check (CI only).

Mints report tokens directly with the CI-only Mcp signing key (the
public minting endpoint is T14) for the seeded Org A owner, then
asserts over stateless Streamable HTTP: Owner lists 4 tools, Viewer
lists 3 (no recommendations), get_performance_summary returns
non-zero seeded spend, and a user-audience token is rejected 401.
"""
import base64
import hashlib
import hmac
import json
import os
import sys
import time
import urllib.request
import uuid
from datetime import date, timedelta

API = os.environ.get("ADPILOT_API_URL", "http://localhost:5000")
MCP = os.environ.get("ADPILOT_MCP_URL", "http://localhost:5100")
KEY = os.environ["ADPILOT_MCP_SIGNING_KEY"].encode()


def b64(raw: bytes) -> str:
    return base64.urlsafe_b64encode(raw).rstrip(b"=").decode()


def mint(user_id: str, org_id: str, role: str, audience: str = "mcp") -> str:
    now = int(time.time())
    header = {"alg": "HS256", "typ": "JWT"}
    payload = {
        "iss": "adpilot",
        "aud": audience,
        "sub": user_id,
        "org_id": org_id,
        "role": role,
        "report_id": str(uuid.uuid4()),
        "scope": "read",
        "jti": str(uuid.uuid4()),
        "iat": now,
        "nbf": now,
        "exp": now + 600,
    }
    signing_input = (
        b64(json.dumps(header).encode()) + "." + b64(json.dumps(payload).encode())
    )
    signature = hmac.new(KEY, signing_input.encode(), hashlib.sha256).digest()
    return signing_input + "." + b64(signature)


def post(url: str, body: dict, headers: dict) -> tuple[int, str]:
    request = urllib.request.Request(
        url,
        data=json.dumps(body).encode(),
        headers={"Content-Type": "application/json", **headers},
        method="POST",
    )
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def rpc(token: str, method: str, params: dict) -> tuple[int, dict]:
    status, text = post(
        MCP + "/mcp",
        {"jsonrpc": "2.0", "id": 1, "method": method, "params": params},
        {
            "Authorization": f"Bearer {token}",
            "Accept": "application/json, text/event-stream",
            "MCP-Protocol-Version": "2025-06-18",
        },
    )
    if text.lstrip().startswith("{"):
        return status, json.loads(text)
    data = "\n".join(
        line[5:].strip()
        for line in text.splitlines()
        if line.startswith("data:")
    )
    return status, json.loads(data) if data else {}


def main() -> int:
    status, text = post(
        API + "/api/v1/auth/login",
        {"email": "a-owner@adpilot.local", "password": "AdPilot!Demo2026"},
        {},
    )
    assert status == 200, f"login failed: {status} {text}"
    access = json.loads(text)["accessToken"]

    request = urllib.request.Request(
        API + "/api/v1/me", headers={"Authorization": f"Bearer {access}"}
    )
    with urllib.request.urlopen(request, timeout=30) as response:
        me = json.loads(response.read().decode())
    user_id = me["user"]["id"]
    org_id = me["activeOrganization"]["id"]

    owner = mint(user_id, org_id, "Owner")
    status, body = rpc(owner, "tools/list", {})
    assert status == 200, f"owner tools/list: {status} {body}"
    tools = [t["name"] for t in body["result"]["tools"]]
    assert len(tools) == 4, f"owner tools: {tools}"
    assert "get_budget_recommendations" in tools, tools

    viewer = mint(user_id, org_id, "Viewer")
    status, body = rpc(viewer, "tools/list", {})
    assert status == 200, f"viewer tools/list: {status} {body}"
    tools = [t["name"] for t in body["result"]["tools"]]
    assert len(tools) == 3, f"viewer tools: {tools}"
    assert "get_budget_recommendations" not in tools, tools

    to = date.today() - timedelta(days=1)
    frm = to - timedelta(days=29)
    status, body = rpc(
        owner,
        "tools/call",
        {
            "name": "get_performance_summary",
            "arguments": {
                "dateFrom": frm.isoformat(),
                "dateTo": to.isoformat(),
            },
        },
    )
    assert status == 200, f"summary call: {status} {body}"
    result = body["result"]
    assert not result.get("isError"), f"summary error: {result}"
    spend = result["structuredContent"]["data"]["totals"]["spend"]["value"]
    assert float(spend) > 0, f"seeded spend must be non-zero, got {spend}"

    user_audience = mint(user_id, org_id, "Owner", audience="adpilot-api")
    status, _ = rpc(user_audience, "tools/list", {})
    assert status == 401, f"user-audience token must 401, got {status}"

    print(f"MCP smoke OK: 4 owner tools, 3 viewer tools, spend={spend}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
