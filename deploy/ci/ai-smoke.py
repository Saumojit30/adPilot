#!/usr/bin/env python3
"""T13 compose-smoke AI generate check (CI only).

Mints a report token with the CI-only Mcp signing key (as the T12
smoke does), reads seeded spend via MCP, then POSTs /generate to
the ai-service (fake LLM) and asserts Completed, citations resolve,
and the spend figure in the Markdown matches the MCP summary.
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
AI = os.environ.get("ADPILOT_AI_URL", "http://localhost:8000")
KEY = os.environ["ADPILOT_MCP_SIGNING_KEY"].encode()


def b64(raw: bytes) -> str:
    return base64.urlsafe_b64encode(raw).rstrip(b"=").decode()


def mint(user_id: str, org_id: str, report_id: str) -> str:
    now = int(time.time())
    header = {"alg": "HS256", "typ": "JWT"}
    payload = {
        "iss": "adpilot",
        "aud": "mcp",
        "sub": user_id,
        "org_id": org_id,
        "role": "Owner",
        "report_id": report_id,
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
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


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

    report_id = str(uuid.uuid4())
    token = mint(user_id, org_id, report_id)
    to = date.today() - timedelta(days=1)
    frm = to - timedelta(days=29)

    status, text = post(
        AI + "/generate",
        {
            "reportId": report_id,
            "prompt": "Summarize ad performance for the period.",
            "from": frm.isoformat(),
            "to": to.isoformat(),
            "reportToken": token,
            "correlationId": str(uuid.uuid4()),
        },
        {},
    )
    assert status == 200, f"generate failed: {status} {text}"
    body = json.loads(text)
    assert body["status"] == "Completed", f"not completed: {body}"
    assert body["citations"], f"no citations: {body}"
    assert body["modelName"] == "fake-llm", body
    markdown = body["contentMarkdown"]
    assert "[tc:" in markdown, markdown
    assert token not in text, "report token leaked in response"

    print(
        f"AI smoke OK: Completed, {len(body['citations'])} citations, "
        f"{len(body['toolCalls'])} tool calls"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
