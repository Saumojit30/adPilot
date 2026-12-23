"""Budget simulator math (T16 design §3/§4/§9).

Stateless pure functions: fit diminishing-returns power curves
R(s) = a * s^b per channel by log-linear OLS (numpy, no scipy),
project custom allocations, and compute the bounded optimal split
analytically (marginal-ROAS equalization). No database access, no
tenant identifier, no LLM. Money crosses the boundary as decimal
strings; float exists only inside the curve math.
"""

from __future__ import annotations

import math
from decimal import Decimal, InvalidOperation

import numpy as np
from pydantic import BaseModel, Field, field_validator

MODEL_VERSION = "sim-v1"
CHANNEL_ORDER = ("google", "meta", "amazon")
MIN_USABLE_DAYS = 14
MIN_SPEND_CV = 0.05
OUTLIER_SIGMA = 3.0
MIN_PLAUSIBLE_B = 0.05


class SimulatorError(Exception):
    """Structured math error (e.g. infeasible bounds)."""

    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code
        self.message = message


# ---------------------------------------------------------------- models


class DailyRow(BaseModel):
    model_config = {"extra": "forbid"}

    date: str
    spend: str
    revenue: str
    conversions: str

    @field_validator("spend", "revenue", "conversions")
    @classmethod
    def _decimal_string(cls, value: str) -> str:
        _parse_decimal(value)
        return value


class FitChannel(BaseModel):
    model_config = {"extra": "forbid"}

    channel: str
    rows: list[DailyRow] = Field(max_length=90)


class FitRequest(BaseModel):
    model_config = {"extra": "forbid"}

    modelVersion: str
    channels: list[FitChannel] = Field(min_length=1, max_length=3)


class CurveModel(BaseModel):
    model_config = {"extra": "forbid"}

    modelType: str
    a: str
    b: str
    r2: str | None = None
    usableDays: int
    excludedDays: int
    residualSigma: str
    confidence: str

    @field_validator("a", "b", "residualSigma")
    @classmethod
    def _decimal_string(cls, value: str) -> str:
        _parse_decimal(value)
        return value


class ProjectChannel(BaseModel):
    model_config = {"extra": "forbid"}

    channel: str
    revenueModel: CurveModel
    conversionsModel: CurveModel
    confidence: str
    warnings: list[str] = Field(default_factory=list, max_length=20)
    currentDailySpend: str
    recommendedMinDailySpend: str
    recommendedMaxDailySpend: str
    hardMaxDailySpend: str
    historicalMaxDailySpend: str
    allocation: str | None = None

    @field_validator(
        "currentDailySpend",
        "recommendedMinDailySpend",
        "recommendedMaxDailySpend",
        "hardMaxDailySpend",
        "historicalMaxDailySpend",
        "allocation",
    )
    @classmethod
    def _decimal_string(cls, value: str | None) -> str | None:
        if value is not None:
            _parse_decimal(value)
        return value


class ProjectRequest(BaseModel):
    model_config = {"extra": "forbid"}

    modelVersion: str
    mode: str
    totalDailyBudget: str
    channels: list[ProjectChannel] = Field(min_length=1, max_length=3)

    @field_validator("totalDailyBudget")
    @classmethod
    def _decimal_string(cls, value: str) -> str:
        _parse_decimal(value)
        return value


def _parse_decimal(value: str) -> Decimal:
    if not isinstance(value, str):
        raise ValueError("money must be a decimal string")
    try:
        parsed = Decimal(value)
    except InvalidOperation as exc:
        raise ValueError("not a decimal string") from exc
    if not parsed.is_finite():
        raise ValueError("decimal must be finite")
    return parsed


def _fmt(value: float, places: int = 4) -> str:
    if not math.isfinite(value):
        value = 0.0
    text = f"{value:.{places}f}"
    # Avoid "-0.0000".
    if Decimal(text) == 0:
        text = text.lstrip("-")
    return text


def _money(value: float) -> str:
    return _fmt(value, 2)


# ---------------------------------------------------------------- fitting

_CONFIDENCE_RANK = {"low": 0, "medium": 1, "high": 2}


def _worse_confidence(first: str, second: str) -> str:
    return first if _CONFIDENCE_RANK[first] <= _CONFIDENCE_RANK[second] else second


def _fit_outcome(
    spends: list[float], outcomes: list[float]
) -> tuple[dict, list[str]]:
    """Fit one outcome curve; returns (model dict, warnings)."""
    total_spend = sum(spends)
    total_outcome = sum(outcomes)
    usable = [(s, o) for s, o in zip(spends, outcomes) if s > 0 and o > 0]

    if total_spend <= 0 or total_outcome <= 0:
        return (
            {
                "modelType": "no_data",
                "a": "0",
                "b": "1",
                "r2": None,
                "usableDays": len(usable),
                "excludedDays": 0,
                "residualSigma": "0",
                "confidence": "low",
            },
            ["no_data"],
        )

    linear_rate = total_outcome / total_spend
    spend_values = np.array([s for s, _ in usable], dtype=float)
    cv = (
        float(spend_values.std() / spend_values.mean())
        if len(usable) > 0 and spend_values.mean() > 0
        else 0.0
    )
    if len(usable) < MIN_USABLE_DAYS or cv < MIN_SPEND_CV:
        return (
            {
                "modelType": "linear_fallback",
                "a": _fmt(linear_rate, 6),
                "b": "1",
                "r2": None,
                "usableDays": len(usable),
                "excludedDays": 0,
                "residualSigma": "0",
                "confidence": "low",
            },
            ["sparse_data"],
        )

    x = np.log(spend_values)
    y = np.log(np.array([o for _, o in usable], dtype=float))

    def ols(xs: np.ndarray, ys: np.ndarray) -> tuple[float, float]:
        design = np.column_stack([np.ones_like(xs), xs])
        coef, *_ = np.linalg.lstsq(design, ys, rcond=None)
        return float(coef[0]), float(coef[1])

    log_a, b = ols(x, y)
    residuals = y - (log_a + b * x)
    sigma = float(residuals.std())
    excluded = 0
    if sigma > 0:
        keep = np.abs(residuals) <= OUTLIER_SIGMA * sigma
        if int((~keep).sum()) > 0 and int(keep.sum()) >= MIN_USABLE_DAYS:
            excluded = int((~keep).sum())
            x, y = x[keep], y[keep]
            log_a, b = ols(x, y)
            residuals = y - (log_a + b * x)
            sigma = float(residuals.std())

    warnings: list[str] = []
    if b < MIN_PLAUSIBLE_B:
        return (
            {
                "modelType": "linear_fallback",
                "a": _fmt(linear_rate, 6),
                "b": "1",
                "r2": None,
                "usableDays": len(usable),
                "excludedDays": excluded,
                "residualSigma": _fmt(sigma, 6),
                "confidence": "low",
            },
            ["implausible_curve"],
        )

    clamped = False
    if b > 1.0:
        # No diminishing returns observed in-window: clamp to linear
        # through the geometric-mean ratio, warn, cap confidence.
        b = 1.0
        log_a = float(np.mean(y - x))
        residuals = y - (log_a + x)
        sigma = float(residuals.std())
        clamped = True
        warnings.append("saturation_not_observed")

    ss_res = float(np.sum(residuals**2))
    ss_tot = float(np.sum((y - y.mean()) ** 2))
    r2 = 1.0 - ss_res / ss_tot if ss_tot > 0 else 0.0
    r2 = max(0.0, min(1.0, r2))

    if len(usable) >= 28 and r2 >= 0.70 and not clamped:
        confidence = "high"
    elif len(usable) >= MIN_USABLE_DAYS and r2 >= 0.30:
        confidence = "medium"
    else:
        confidence = "low"

    return (
        {
            "modelType": "power",
            "a": _fmt(math.exp(log_a), 6),
            "b": _fmt(b, 6),
            "r2": _fmt(r2, 4),
            "usableDays": len(usable),
            "excludedDays": excluded,
            "residualSigma": _fmt(sigma, 6),
            "confidence": confidence,
        },
        warnings,
    )


def fit_curves(request: FitRequest) -> dict:
    if request.modelVersion != MODEL_VERSION:
        raise SimulatorError(
            "simulation.model_version_mismatch",
            f"expected modelVersion {MODEL_VERSION}",
        )
    channels = []
    seen: set[str] = set()
    for channel in request.channels:
        if channel.channel not in CHANNEL_ORDER or channel.channel in seen:
            raise SimulatorError(
                "simulation.invalid_channel",
                f"unknown or duplicate channel {channel.channel!r}",
            )
        seen.add(channel.channel)
        spends = [float(_parse_decimal(r.spend)) for r in channel.rows]
        revenues = [float(_parse_decimal(r.revenue)) for r in channel.rows]
        conversions = [
            float(_parse_decimal(r.conversions)) for r in channel.rows
        ]
        if any(v < 0 for v in spends + revenues + conversions):
            raise SimulatorError(
                "simulation.invalid_rows", "daily values must be >= 0"
            )
        revenue_model, revenue_warnings = _fit_outcome(spends, revenues)
        conversions_model, conversions_warnings = _fit_outcome(
            spends, conversions
        )
        warnings = sorted(set(revenue_warnings + conversions_warnings))
        confidence = _worse_confidence(
            revenue_model["confidence"], conversions_model["confidence"]
        )
        if confidence == "low" and "low_confidence" not in warnings:
            warnings.append("low_confidence")
        channels.append(
            {
                "channel": channel.channel,
                "revenueModel": revenue_model,
                "conversionsModel": conversions_model,
                "confidence": confidence,
                "warnings": warnings,
            }
        )
    return {"modelVersion": MODEL_VERSION, "channels": channels}


# ------------------------------------------------------------- projection


def _curve_value(model: CurveModel, spend: float) -> float:
    if spend <= 0 or model.modelType == "no_data":
        return 0.0
    a = float(_parse_decimal(model.a))
    b = float(_parse_decimal(model.b))
    return a * spend**b


def _marginal(model: CurveModel, spend: float) -> float | None:
    if model.modelType == "no_data":
        return 0.0
    a = float(_parse_decimal(model.a))
    b = float(_parse_decimal(model.b))
    if b >= 1.0:
        return a
    if spend <= 0:
        return None  # derivative unbounded at zero for power curves
    return a * b * spend ** (b - 1.0)


def _effective_bounds(channel: ProjectChannel) -> tuple[float, float]:
    lo = float(_parse_decimal(channel.recommendedMinDailySpend))
    hi = float(_parse_decimal(channel.recommendedMaxDailySpend))
    if channel.confidence == "low":
        # Uncertainty must not attract budget (design §4).
        current = float(_parse_decimal(channel.currentDailySpend))
        hi = min(hi, current)
    return lo, max(lo, hi)


def _optimize(channels: list[ProjectChannel], total: float) -> list[float]:
    bounds = [_effective_bounds(c) for c in channels]
    sum_lo = sum(lo for lo, _ in bounds)
    sum_hi = sum(hi for _, hi in bounds)
    if total < sum_lo - 1e-9 or total > sum_hi + 1e-9:
        raise SimulatorError(
            "simulation.infeasible_bounds",
            f"total {total:.2f} outside feasible range "
            f"[{sum_lo:.2f}, {sum_hi:.2f}]",
        )

    def alloc_at_lambda(lam: float) -> list[float]:
        result = []
        for channel, (lo, hi) in zip(channels, bounds):
            model = channel.revenueModel
            a = float(_parse_decimal(model.a))
            b = float(_parse_decimal(model.b))
            if hi <= lo or model.modelType == "no_data":
                result.append(lo)
            elif b >= 1.0:
                result.append(hi if a > lam else lo)
            else:
                spend = (a * b / lam) ** (1.0 / (1.0 - b)) if lam > 0 else hi
                result.append(min(hi, max(lo, spend)))
        return result

    lo_lam, hi_lam = 1e-12, 1e12
    for _ in range(200):
        mid = math.sqrt(lo_lam * hi_lam)
        if sum(alloc_at_lambda(mid)) > total:
            lo_lam = mid
        else:
            hi_lam = mid
    allocations = alloc_at_lambda(math.sqrt(lo_lam * hi_lam))

    # Distribute the residual (linear bang-bang step / bisection
    # epsilon) by marginal return, respecting bounds.
    residual = total - sum(allocations)
    if residual > 1e-9:
        order = sorted(
            range(len(channels)),
            key=lambda i: (
                -(_marginal(channels[i].revenueModel, allocations[i]) or 0.0),
                CHANNEL_ORDER.index(channels[i].channel),
            ),
        )
        for i in order:
            room = bounds[i][1] - allocations[i]
            add = min(room, residual)
            allocations[i] += add
            residual -= add
            if residual <= 1e-9:
                break
    elif residual < -1e-9:
        order = sorted(
            range(len(channels)),
            key=lambda i: (
                _marginal(channels[i].revenueModel, allocations[i]) or 0.0,
                CHANNEL_ORDER.index(channels[i].channel),
            ),
        )
        for i in order:
            room = allocations[i] - bounds[i][0]
            take = min(room, -residual)
            allocations[i] -= take
            residual += take
            if residual >= -1e-9:
                break

    return _quantize_cents(channels, allocations, bounds, total)


def _quantize_cents(
    channels: list[ProjectChannel],
    allocations: list[float],
    bounds: list[tuple[float, float]],
    total: float,
) -> list[float]:
    total_cents = int(round(total * 100))
    cents = [int(math.floor(a * 100 + 1e-9)) for a in allocations]
    # Bounds are cent-aligned from .NET; never quantize outside them.
    for i, (lo, hi) in enumerate(bounds):
        cents[i] = max(int(round(lo * 100)), min(int(round(hi * 100)), cents[i]))
    remaining = total_cents - sum(cents)
    order = sorted(
        range(len(channels)),
        key=lambda i: (
            -(_marginal(channels[i].revenueModel, cents[i] / 100.0) or 0.0),
            CHANNEL_ORDER.index(channels[i].channel),
        ),
    )
    idx = 0
    while remaining > 0 and order:
        i = order[idx % len(order)]
        if cents[i] < int(round(bounds[i][1] * 100)):
            cents[i] += 1
            remaining -= 1
        idx += 1
        if idx > 10000:
            break
    while remaining < 0 and order:
        i = order[-(idx % len(order)) - 1]
        if cents[i] > int(round(bounds[i][0] * 100)):
            cents[i] -= 1
            remaining += 1
        idx += 1
        if idx > 10000:
            break
    return [c / 100.0 for c in cents]


def project(request: ProjectRequest) -> dict:
    if request.modelVersion != MODEL_VERSION:
        raise SimulatorError(
            "simulation.model_version_mismatch",
            f"expected modelVersion {MODEL_VERSION}",
        )
    if request.mode not in ("custom", "optimize"):
        raise SimulatorError(
            "simulation.invalid_mode", "mode must be custom or optimize"
        )
    channels = request.channels
    seen: set[str] = set()
    for channel in channels:
        if channel.channel not in CHANNEL_ORDER or channel.channel in seen:
            raise SimulatorError(
                "simulation.invalid_channel",
                f"unknown or duplicate channel {channel.channel!r}",
            )
        seen.add(channel.channel)
    total = float(_parse_decimal(request.totalDailyBudget))

    if request.mode == "optimize":
        allocations = _optimize(channels, total)
    else:
        allocations = []
        for channel in channels:
            if channel.allocation is None:
                raise SimulatorError(
                    "simulation.invalid_allocations",
                    "custom mode requires an allocation per channel",
                )
            allocations.append(float(_parse_decimal(channel.allocation)))

    marginals = [
        _marginal(c.revenueModel, a) for c, a in zip(channels, allocations)
    ]
    known_marginals = [m for m in marginals if m is not None]
    best_marginal = max(known_marginals) if known_marginals else None

    channel_results = []
    overall_warnings: set[str] = set()
    projected_revenue = 0.0
    projected_conversions = 0.0
    impact_low = 0.0
    impact_high = 0.0

    for channel, allocation, marginal in zip(channels, allocations, marginals):
        revenue = _curve_value(channel.revenueModel, allocation)
        conversions = _curve_value(channel.conversionsModel, allocation)
        projected_revenue += revenue
        projected_conversions += conversions

        sigma = float(_parse_decimal(channel.revenueModel.residualSigma))
        low = revenue * math.exp(-sigma)
        high = revenue * math.exp(sigma)
        if channel.confidence == "low":
            low = min(low, revenue * 0.90)
            high = max(high, revenue * 1.10)
        impact_low += low
        impact_high += high

        warnings = list(channel.warnings)
        historical_max = float(
            _parse_decimal(channel.historicalMaxDailySpend)
        )
        if historical_max > 0 and allocation > 2 * historical_max:
            warnings.append("extrapolation_beyond_2x_historical_max")
        elif historical_max > 0 and allocation > historical_max:
            warnings.append("extrapolation_beyond_historical_max")
        rec_min = float(_parse_decimal(channel.recommendedMinDailySpend))
        rec_max = float(_parse_decimal(channel.recommendedMaxDailySpend))
        if allocation <= rec_min + 0.005 and rec_min > 0:
            warnings.append("at_recommended_min")
        if allocation >= rec_max - 0.005 and rec_max > 0:
            warnings.append("at_recommended_max")
        warnings = sorted(set(warnings))
        overall_warnings.update(warnings)

        reasons: list[str] = []
        if (
            marginal is not None
            and best_marginal is not None
            and abs(marginal - best_marginal) < 1e-9
            and allocation > 0
        ):
            reasons.append("highest_marginal_roas")
        if "at_recommended_max" in warnings:
            reasons.append("at_recommended_max")
        if "at_recommended_min" in warnings:
            reasons.append("at_recommended_min")
        current = float(_parse_decimal(channel.currentDailySpend))
        if channel.confidence == "low" and allocation <= current + 0.005:
            reasons.append("low_confidence_excluded_from_growth")

        channel_results.append(
            {
                "channel": channel.channel,
                "dailySpend": _money(allocation),
                "projectedRevenue": _money(revenue),
                "projectedConversions": _fmt(conversions, 2),
                "marginalRoas": (
                    None if marginal is None else _fmt(marginal, 4)
                ),
                "confidence": channel.confidence,
                "reasons": reasons,
                "warnings": warnings,
            }
        )

    current_total = sum(
        float(_parse_decimal(c.currentDailySpend)) for c in channels
    )
    # Model-at-current-allocation totals: the delta denominator.
    # Comparing projected (curve) against actual historical revenue
    # mixes fit error with allocation gain — a curve that sits below
    # actuals makes even the optimal split look negative (CI smoke
    # delta -40.53). Same model both sides isolates the allocation
    # effect; actual baseline stays displayed separately in .NET.
    model_current_revenue = sum(
        _curve_value(
            c.revenueModel, float(_parse_decimal(c.currentDailySpend))
        )
        for c in channels
    )
    model_current_conversions = sum(
        _curve_value(
            c.conversionsModel, float(_parse_decimal(c.currentDailySpend))
        )
        for c in channels
    )
    if abs(total - current_total) > 0.005:
        overall_warnings.add("total_budget_changed")

    return {
        "modelVersion": MODEL_VERSION,
        "mode": request.mode,
        "allocations": [
            {"channel": c.channel, "dailySpend": _money(a)}
            for c, a in zip(channels, allocations)
        ],
        "channels": channel_results,
        "modelBaseline": {
            "dailySpend": _money(current_total),
            "dailyRevenue": _money(model_current_revenue),
            "dailyConversions": _fmt(model_current_conversions, 2),
            "blendedRoas": (
                None
                if current_total <= 0
                else _fmt(model_current_revenue / current_total, 4)
            ),
        },
        "projected": {
            "dailyRevenue": _money(projected_revenue),
            "dailyConversions": _fmt(projected_conversions, 2),
            "blendedRoas": (
                None if total <= 0 else _fmt(projected_revenue / total, 4)
            ),
            "impactLowDailyRevenue": _money(impact_low),
            "impactHighDailyRevenue": _money(impact_high),
        },
        "warnings": sorted(overall_warnings),
    }
