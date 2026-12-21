#!/usr/bin/env python3
"""T14 compose-smoke report flow (CI only).

Real chain: Api queues -> Worker claims + mints report token ->
ai-service (fake LLM) -> MCP tools -> validator -> persisted
Completed with citations. Asserts tool-call log, Markdown export,
and Viewer read-but-cannot-generate (invited Viewer). Independently
readable step: the parked KPI Playwright test does not mask this.
"""
import json
import os
import sys
import time
import urllib.error
import urllib.request
import uuid
from datetime import date, timedelta

API = os.environ.get("ADPILOT_API_URL", "http://localhost:5000")


def call(method, path, token=None, body=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(
        API + path,
        data=json.dumps(body).encode() if body is not None else None,
        headers=headers,
        method=method,
    )
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def login(email, password):
    status, text = call(
        "POST", "/api/v1/auth/login", body={"email": email, "password": password}
    )
    assert status == 200, f"login {email} failed: {status} {text}"
    return json.loads(text)


def main() -> int:
    owner = login("a-owner@adpilot.local", "AdPilot!Demo2026")
    owner_token = owner["accessToken"]
    org_id = owner["activeOrganization"]["id"]
    assert "reports.generate" in owner["permissions"], owner["permissions"]

    to = date.today() - timedelta(days=1)
    frm = to - timedelta(days=29)
    status, text = call(
        "POST",
        "/api/v1/reports",
        owner_token,
        {
            "prompt": "Summarize ad performance for the period.",
            "from": frm.isoformat(),
            "to": to.isoformat(),
        },
    )
    assert status == 202, f"queue failed: {status} {text}"
    report_id = json.loads(text)["id"]

    detail = None
    for attempt in range(36):  # ~180s: 10s tick + generation
        status, text = call("GET", f"/api/v1/reports/{report_id}", owner_token)
        assert status == 200, f"detail failed: {status} {text}"
        detail = json.loads(text)
        print(f"poll {attempt}: {detail['status']}")
        if detail["status"] in ("Completed", "Failed"):
            break
        time.sleep(5)
    assert detail and detail["status"] == "Completed", f"not completed: {detail}"
    assert "[tc:" in detail["contentMarkdown"], detail["contentMarkdown"]
    assert detail["citations"], detail
    assert detail["modelName"] == "fake-llm", detail

    status, text = call(
        "GET", f"/api/v1/reports/{report_id}/tool-calls", owner_token
    )
    assert status == 200, f"tool-calls failed: {status} {text}"
    tool_calls = json.loads(text)
    assert tool_calls, "empty tool-call log"
    cited = {c["toolCallId"] for c in detail["citations"]}
    logged = {c["toolCallId"] for c in tool_calls}
    assert cited <= logged, f"citations {cited} not in log {logged}"

    status, text = call(
        "GET", f"/api/v1/reports/{report_id}/export?format=md", owner_token
    )
    assert status == 200, f"export failed: {status} {text}"
    assert "[tc:" in text and "## Citations" in text, text[:500]

    # Viewer: invite -> register -> accept -> read yes, generate 403.
    viewer_email = f"viewer-{uuid.uuid4().hex[:8]}@example.com"
    status, text = call(
        "POST",
        "/api/v1/organizations/current/invitations",
        owner_token,
        {"email": viewer_email, "role": "Viewer"},
    )
    assert status in (200, 201), f"invite failed: {status} {text}"
    accept_url = json.loads(text)["acceptUrl"]
    invite_token = accept_url.split("/")[2]

    status, text = call(
        "POST",
        "/api/v1/auth/register",
        body={
            "email": viewer_email,
            "password": "Str0ng!passw0rd",
            "displayName": "Smoke Viewer",
        },
    )
    assert status in (200, 201), f"register failed: {status} {text}"
    viewer = login(viewer_email, "Str0ng!passw0rd")
    status, text = call(
        "POST",
        f"/api/v1/invitations/{invite_token}/accept",
        viewer["accessToken"],
        {},
    )
    assert status == 200, f"accept failed: {status} {text}"
    viewer = login(viewer_email, "Str0ng!passw0rd")
    if not viewer["activeOrganization"] or (
        viewer["activeOrganization"]["id"] != org_id
    ):
        status, text = call(
            "POST",
            "/api/v1/auth/switch-organization",
            viewer["accessToken"],
            {
                "organizationId": org_id,
                "refreshToken": viewer["refreshToken"],
            },
        )
        assert status == 200, f"switch failed: {status} {text}"
        viewer = json.loads(text)
    viewer_token = viewer["accessToken"]
    assert "reports.read" in viewer["permissions"], viewer["permissions"]
    assert "reports.generate" not in viewer["permissions"], viewer["permissions"]

    status, _ = call("GET", f"/api/v1/reports/{report_id}", viewer_token)
    assert status == 200, f"viewer read failed: {status}"
    status, text = call(
        "POST",
        "/api/v1/reports",
        viewer_token,
        {
            "prompt": "Summarize",
            "from": frm.isoformat(),
            "to": to.isoformat(),
        },
    )
    assert status == 403, f"viewer generate not forbidden: {status} {text}"

    print(
        f"Report smoke OK: Completed, {len(detail['citations'])} citations, "
        f"{len(tool_calls)} tool calls, export + viewer gate verified"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
