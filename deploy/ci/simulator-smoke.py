#!/usr/bin/env python3
"""T16 compose-smoke simulator flow (CI only).

Real chain: seeded Org A login -> baseline (Google+Meta, medium
confidence, saturation warning) -> optimize at baseline total
(corrected direction Meta->Google, Meta at recommended min,
cent-exact total) -> save scenario -> accept -> ai-service math
endpoints reject a missing service token. Independently readable
step: the parked KPI Playwright test does not mask this verdict.
"""
import json
import os
import sys
import urllib.error
import urllib.request
from decimal import Decimal

API = os.environ.get("ADPILOT_API_URL", "http://localhost:5000")
AI = os.environ.get("ADPILOT_AI_URL", "http://localhost:8000")


def call(base, method, path, token=None, body=None, headers=None):
    all_headers = {"Content-Type": "application/json"}
    if token:
        all_headers["Authorization"] = f"Bearer {token}"
    if headers:
        all_headers.update(headers)
    request = urllib.request.Request(
        base + path,
        data=json.dumps(body).encode() if body is not None else None,
        headers=all_headers,
        method=method,
    )
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def main() -> int:
    status, text = call(
        API, "POST", "/api/v1/auth/login",
        body={"email": "a-owner@adpilot.local",
              "password": "AdPilot!Demo2026"},
    )
    assert status == 200, f"login failed: {status} {text}"
    owner = json.loads(text)
    token = owner["accessToken"]
    assert "simulations.read" in owner["permissions"], owner["permissions"]
    assert "simulations.save" in owner["permissions"], owner["permissions"]

    # Baseline may precede the first Worker sync tick; poll briefly.
    baseline = None
    for _ in range(18):
        status, text = call(
            API, "GET", "/api/v1/simulations/baseline?days=30", token)
        assert status == 200, f"baseline failed: {status} {text}"
        baseline = json.loads(text)
        if Decimal(baseline["totalDailyBudget"]) > 0:
            break
        import time
        time.sleep(10)
    assert baseline is not None
    assert Decimal(baseline["totalDailyBudget"]) > 0, baseline
    channels = {c["channel"]: c for c in baseline["channels"]}
    assert set(channels) == {"google", "meta"}, channels.keys()
    for channel in channels.values():
        assert channel["confidence"] in ("medium", "high"), channel
        assert Decimal(channel["model"]["exponent"]) <= 1, channel
    assert "saturation_not_observed" in channels["google"]["warnings"] \
        or "saturation_not_observed" in channels["meta"]["warnings"], baseline

    total = baseline["totalDailyBudget"]
    status, text = call(
        API, "POST", "/api/v1/simulations/project", token,
        {"windowDays": 30, "mode": "optimize", "totalDailyBudget": total},
    )
    assert status == 200, f"optimize failed: {status} {text}"
    project = json.loads(text)
    projected = {c["channel"]: c for c in project["channels"]}
    # Corrected seeded direction (design §13): marginal ROAS is
    # higher on Google, so the optimizer shifts Meta -> Google and
    # Meta sits at its recommended minimum.
    meta_min = Decimal(channels["meta"]["recommendedMinDailySpend"])
    meta_spend = Decimal(projected["meta"]["dailySpend"])
    assert abs(meta_spend - meta_min) <= Decimal("0.01"), projected
    assert Decimal(projected["google"]["dailySpend"]) > \
        Decimal(channels["google"]["currentDailySpend"]), projected
    spend_sum = sum(Decimal(c["dailySpend"]) for c in project["channels"])
    assert spend_sum == Decimal(total), (spend_sum, total)
    assert Decimal(project["delta"]["dailyRevenue"]) > 0, project

    # Save + accept the optimized split as a scenario.
    status, text = call(
        API, "POST", "/api/v1/simulations/scenarios", token,
        {
            "name": "CI optimal split",
            "windowDays": 30,
            "mode": "optimize",
            "totalDailyBudget": total,
        },
    )
    assert status == 201, f"save failed: {status} {text}"
    scenario = json.loads(text)
    assert scenario["status"] == "Saved", scenario
    status, text = call(
        API, "POST",
        f"/api/v1/simulations/scenarios/{scenario['id']}/accept",
        token, {},
    )
    assert status == 200, f"accept failed: {status} {text}"
    assert json.loads(text)["status"] == "Accepted", text

    # ai-service math endpoints fail closed without the token.
    status, text = call(
        AI, "POST", "/internal/simulations/fit",
        body={"channels": []},
    )
    assert status == 401, f"unauthenticated fit not rejected: {status} {text}"

    print("simulator smoke OK:", json.dumps({
        "total": total,
        "google": projected["google"]["dailySpend"],
        "meta": projected["meta"]["dailySpend"],
        "deltaRevenue": project["delta"]["dailyRevenue"],
    }))
    return 0


if __name__ == "__main__":
    sys.exit(main())
