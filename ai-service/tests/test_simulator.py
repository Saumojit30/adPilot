"""T16 simulator math tests: fit, fallback, optimizer, auth (design §3/§4/§9)."""

from __future__ import annotations

import math

import pytest
from fastapi.testclient import TestClient

from app.config import Settings
from app.main import create_app
from app.simulator import (
    FitRequest,
    ProjectRequest,
    SimulatorError,
    fit_curves,
    project,
)

TOKEN = "test-service-token"


def rows_for(spends, revenue_fn, conv_fn=None):
    rows = []
    for i, spend in enumerate(spends):
        rows.append(
            {
                "date": f"2026-11-{i + 1:02d}" if i < 30 else "2026-12-01",
                "spend": f"{spend:.2f}",
                "revenue": f"{revenue_fn(spend):.2f}",
                "conversions": f"{(conv_fn or (lambda s: s / 50))(spend):.2f}",
            }
        )
    return rows


def fit_one(spends, revenue_fn):
    result = fit_curves(
        FitRequest(
            modelVersion="sim-v1",
            channels=[
                {"channel": "google", "rows": rows_for(spends, revenue_fn)}
            ],
        )
    )
    return result["channels"][0]


def curve(a, b, confidence="medium", model_type="power", sigma="0.05"):
    return {
        "modelType": model_type,
        "a": str(a),
        "b": str(b),
        "r2": "0.9000",
        "usableDays": 30,
        "excludedDays": 0,
        "residualSigma": sigma,
        "confidence": confidence,
    }


def project_channel(channel, a, b, current, confidence="medium", allocation=None):
    body = {
        "channel": channel,
        "revenueModel": curve(a, b, confidence),
        "conversionsModel": curve(0.02, 0.9, confidence),
        "confidence": confidence,
        "warnings": [],
        "currentDailySpend": f"{current:.2f}",
        "recommendedMinDailySpend": f"{current * 0.5:.2f}",
        "recommendedMaxDailySpend": f"{current * 1.5:.2f}",
        "hardMaxDailySpend": f"{current * 3:.2f}",
        "historicalMaxDailySpend": f"{current * 1.2:.2f}",
    }
    if allocation is not None:
        body["allocation"] = f"{allocation:.2f}"
    return body


def test_fit_recovers_known_power_curve():
    spends = [500 + 37 * i for i in range(30)]
    channel = fit_one(spends, lambda s: 12.0 * s**0.6)
    model = channel["revenueModel"]
    assert model["modelType"] == "power"
    assert abs(float(model["b"]) - 0.6) < 0.02
    assert abs(float(model["a"]) - 12.0) < 1.0
    assert channel["confidence"] in ("medium", "high")


def test_sparse_channel_linear_fallback_low_confidence():
    spends = [1000 + 10 * i for i in range(10)]
    channel = fit_one(spends, lambda s: 3.0 * s)
    assert channel["revenueModel"]["modelType"] == "linear_fallback"
    assert channel["confidence"] == "low"
    assert "sparse_data" in channel["warnings"]


def test_no_data_channel():
    channel = fit_one([0] * 30, lambda s: 0)
    assert channel["revenueModel"]["modelType"] == "no_data"
    assert "no_data" in channel["warnings"]


def test_near_linear_clamps_exponent_with_saturation_warning():
    spends = [800 + 25 * i for i in range(30)]
    channel = fit_one(spends, lambda s: 3.0 * s**1.05 / 100)
    model = channel["revenueModel"]
    assert float(model["b"]) <= 1.0
    assert "saturation_not_observed" in channel["warnings"]
    assert channel["confidence"] != "high"


def test_outlier_day_excluded_and_reported():
    spends = [1000 + 20 * i for i in range(30)]

    def revenue(s):
        return 3.0 * s

    rows = rows_for(spends, revenue)
    rows[15]["revenue"] = "300.00"  # collapse day, far off the line
    result = fit_curves(
        FitRequest(
            modelVersion="sim-v1",
            channels=[{"channel": "meta", "rows": rows}],
        )
    )
    model = result["channels"][0]["revenueModel"]
    assert model["excludedDays"] >= 1


def test_optimizer_sum_exact_and_bounds_respected():
    result = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="optimize",
            totalDailyBudget="3000.00",
            channels=[
                project_channel("google", 10, 0.7, 1500),
                project_channel("meta", 14, 0.7, 1500),
            ],
        )
    )
    allocations = [float(a["dailySpend"]) for a in result["allocations"]]
    assert abs(sum(allocations) - 3000.00) < 0.005
    for allocation in allocations:
        assert 750 - 0.01 <= allocation <= 2250 + 0.01
    # Higher-a channel gains budget.
    assert allocations[1] > 1500 > allocations[0] or allocations[1] > allocations[0]


def test_optimizer_linear_bang_bang_to_recommended_max():
    result = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="optimize",
            totalDailyBudget="2000.00",
            channels=[
                project_channel("google", 3.0, 1, 1000),
                project_channel("meta", 3.5, 1, 1000),
            ],
        )
    )
    by_channel = {a["channel"]: a["dailySpend"] for a in result["allocations"]}
    assert by_channel["meta"] == "1500.00"
    assert by_channel["google"] == "500.00"


def test_optimizer_infeasible_bounds_structured_error():
    with pytest.raises(SimulatorError) as exc:
        project(
            ProjectRequest(
                modelVersion="sim-v1",
                mode="optimize",
                totalDailyBudget="100.00",
                channels=[
                    project_channel("google", 3.0, 1, 1000),
                    project_channel("meta", 3.5, 1, 1000),
                ],
            )
        )
    assert exc.value.code == "simulation.infeasible_bounds"


def test_optimizer_never_increases_low_confidence_channel():
    result = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="optimize",
            totalDailyBudget="2000.00",
            channels=[
                project_channel("google", 2.0, 1, 1000),
                project_channel("meta", 9.0, 1, 1000, confidence="low"),
            ],
        )
    )
    by_channel = {a["channel"]: float(a["dailySpend"]) for a in result["allocations"]}
    assert by_channel["meta"] <= 1000.00


def test_model_baseline_is_curve_at_current_allocation():
    # Delta denominator: same model at current split, so fit error
    # vs actuals cannot make the optimal split look negative.
    result = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="optimize",
            totalDailyBudget="2000.00",
            channels=[
                project_channel("google", 3.0, 1, 1000),
                project_channel("meta", 2.9, 1, 1000),
            ],
        )
    )
    assert result["modelBaseline"]["dailySpend"] == "2000.00"
    assert result["modelBaseline"]["dailyRevenue"] == "5900.00"
    assert float(result["projected"]["dailyRevenue"]) > 5900.00

    at_current = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="custom",
            totalDailyBudget="2000.00",
            channels=[
                project_channel("google", 3.0, 1, 1000, allocation=1000),
                project_channel("meta", 2.9, 1, 1000, allocation=1000),
            ],
        )
    )
    assert (
        at_current["projected"]["dailyRevenue"]
        == at_current["modelBaseline"]["dailyRevenue"]
    )


def test_custom_projection_extrapolation_warning_and_marginal():
    result = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="custom",
            totalDailyBudget="4000.00",
            channels=[
                project_channel("google", 3.0, 1, 1000, allocation=3000),
                project_channel("meta", 3.0, 1, 1000, allocation=1000),
            ],
        )
    )
    google = result["channels"][0]
    assert "extrapolation_beyond_2x_historical_max" in google["warnings"]
    assert google["marginalRoas"] == "3.0000"
    assert "total_budget_changed" in result["warnings"]
    assert result["projected"]["blendedRoas"] == "3.0000"


def test_impact_range_widened_for_low_confidence():
    result = project(
        ProjectRequest(
            modelVersion="sim-v1",
            mode="custom",
            totalDailyBudget="1000.00",
            channels=[
                project_channel(
                    "google", 3.0, 1, 1000, confidence="low", allocation=1000
                )
            ],
        )
    )
    projected = result["projected"]
    assert float(projected["impactLowDailyRevenue"]) <= 2700.00
    assert float(projected["impactHighDailyRevenue"]) >= 3300.00


def _client() -> TestClient:
    settings = Settings(
        mcp_base_url="http://mcp.test/mcp", service_token=TOKEN
    )
    return TestClient(create_app(settings=settings))


def _fit_body():
    return {
        "modelVersion": "sim-v1",
        "channels": [
            {
                "channel": "google",
                "rows": rows_for(
                    [1000 + 10 * i for i in range(30)], lambda s: 3 * s
                ),
            }
        ],
    }


def test_internal_endpoint_requires_service_token():
    client = _client()
    assert client.post("/internal/simulations/fit", json=_fit_body()).status_code == 401
    wrong = client.post(
        "/internal/simulations/fit",
        json=_fit_body(),
        headers={"X-AdPilot-Service-Token": "wrong"},
    )
    assert wrong.status_code == 401
    assert TOKEN not in wrong.text


def test_internal_endpoint_with_token_and_unknown_field_rejected():
    client = _client()
    ok = client.post(
        "/internal/simulations/fit",
        json=_fit_body(),
        headers={"X-AdPilot-Service-Token": TOKEN},
    )
    assert ok.status_code == 200
    body = _fit_body()
    body["organizationId"] = "should-not-be-here"
    rejected = client.post(
        "/internal/simulations/fit",
        json=body,
        headers={"X-AdPilot-Service-Token": TOKEN},
    )
    assert rejected.status_code == 400


def test_float_money_in_internal_payload_rejected():
    client = _client()
    body = _fit_body()
    body["channels"][0]["rows"][0]["spend"] = 1000.00
    response = client.post(
        "/internal/simulations/fit",
        json=body,
        headers={"X-AdPilot-Service-Token": TOKEN},
    )
    assert response.status_code == 400


def test_service_token_required_outside_development():
    with pytest.raises(RuntimeError):
        Settings(environment="Production", service_token="").validate()
