"""Numeric validator (FR-6.4, SEC-11). Pure Decimal, no float.

Every non-calendar number in the draft must carry a [tc:N] citation
to a tool call in the same run, and the cited value must appear in
that tool result within half a unit in the last shown digit.
Derived figures cite both inputs and must recompute correctly.
"""

from __future__ import annotations

import re
from dataclasses import dataclass
from decimal import Decimal, InvalidOperation
from itertools import permutations

CITATION_RE = re.compile(r"\[tc:(\d+)\]")
ISO_DATE_RE = re.compile(r"\b\d{4}-\d{2}-\d{2}\b")
UUID_RE = re.compile(
    r"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-"
    r"[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b"
)
# Grouped or plain decimal, optional sign, optional % or x suffix.
NUMBER_RE = re.compile(
    r"(?<![\w.])-?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?(?:%|x)?(?![\w])"
)
CALENDAR_AFTER_RE = re.compile(
    r"^\s*(days?|weeks?|months?|years?|hours?)\b", re.IGNORECASE
)
RECOMMENDATION_ID_RE = re.compile(
    r"recommendation\s+([0-9a-fA-F-]{36})", re.IGNORECASE
)


@dataclass(frozen=True)
class Violation:
    number: str
    citation: int | None
    reason: str

    def as_dict(self) -> dict:
        return {
            "number": self.number,
            "citation": self.citation,
            "reason": self.reason,
        }


def _numeric_leaves(node: object, out: list[Decimal]) -> None:
    if isinstance(node, bool) or node is None:
        return
    if isinstance(node, (int, float)):
        out.append(Decimal(str(node)))
    elif isinstance(node, str):
        text = node.strip().replace(",", "")
        # Skip dates, ids, timestamps: only pure decimal strings count.
        if re.fullmatch(r"-?\d+(?:\.\d+)?", text):
            try:
                out.append(Decimal(text))
            except InvalidOperation:
                pass
    elif isinstance(node, dict):
        for key, value in node.items():
            if key == "toolCallId":
                continue
            _numeric_leaves(value, out)
    elif isinstance(node, (list, tuple)):
        for item in node:
            _numeric_leaves(item, out)


def numeric_leaves(envelope: dict) -> list[Decimal]:
    out: list[Decimal] = []
    _numeric_leaves(envelope.get("data", envelope), out)
    row_count = envelope.get("rowCount")
    if isinstance(row_count, int):
        out.append(Decimal(row_count))
    return out


def _tolerance(shown: str) -> Decimal:
    digits = shown.rstrip("%x").replace(",", "").lstrip("-")
    decimals = len(digits.split(".")[1]) if "." in digits else 0
    return Decimal(1).scaleb(-decimals) / 2


def _matches(value: Decimal, shown: str, leaves: list[Decimal]) -> bool:
    tol = _tolerance(shown)
    for leaf in leaves:
        if abs(leaf - value) <= tol:
            return True
        # Percentage shown for a fraction leaf (0.025 -> 2.5%).
        if shown.endswith("%") and abs(leaf * 100 - value) <= tol:
            return True
    return False


def _derived_matches(
    value: Decimal, shown: str, leaf_sets: list[list[Decimal]]
) -> bool:
    """Recompute pct-change / ratio / difference from two cited inputs."""
    tol = _tolerance(shown)
    pools = [leaf for leaves in leaf_sets for leaf in leaves]
    for a, b in permutations(pools, 2):
        candidates: list[Decimal] = []
        if b != 0:
            candidates.append((a - b) / b * 100)  # percentage change
            candidates.append(a / b)  # ratio / multiplier
            if shown.endswith("%"):
                candidates.append(a / b * 100)
        candidates.append(a - b)
        candidates.append(a + b)
        if any(abs(c - value) <= tol for c in candidates):
            return True
    return False


def _sentence_span(text: str, start: int, end: int) -> str:
    left = max(
        text.rfind(". ", 0, start),
        text.rfind("\n", 0, start),
        text.rfind("; ", 0, start),
    )
    rights = [
        i
        for i in (
            text.find(". ", end),
            text.find("\n", end),
            text.find("; ", end),
        )
        if i != -1
    ]
    right = min(rights) if rights else len(text)
    return text[left + 1 : right]


def validate_draft(
    draft: str, envelopes: dict[int, dict]
) -> list[Violation]:
    violations: list[Violation] = []
    leaves_by_call = {
        call_id: numeric_leaves(env) for call_id, env in envelopes.items()
    }

    # Recommendation ids must come from a recommendations result.
    known_rec_ids: set[str] = set()
    for env in envelopes.values():
        data = env.get("data", {})
        if isinstance(data, dict):
            for rec in data.get("recommendations", []) or []:
                if isinstance(rec, dict) and rec.get("id"):
                    known_rec_ids.add(str(rec["id"]).lower())
    for match in RECOMMENDATION_ID_RE.finditer(draft):
        if match.group(1).lower() not in known_rec_ids:
            violations.append(
                Violation(
                    match.group(1),
                    None,
                    "recommendation id not returned by "
                    "get_budget_recommendations",
                )
            )

    # Mask ISO dates and UUIDs so their digits are not figures.
    masked = ISO_DATE_RE.sub(lambda m: " " * len(m.group()), draft)
    masked = UUID_RE.sub(lambda m: " " * len(m.group()), masked)

    for match in NUMBER_RE.finditer(masked):
        shown = match.group()
        # Citation ids themselves ([tc:1]) are not figures.
        prefix = masked[max(0, match.start() - 4) : match.start()]
        if prefix.endswith("[tc:"):
            continue
        following = masked[match.end() : match.end() + 12]
        if CALENDAR_AFTER_RE.match(following):
            continue  # pure calendar count, e.g. "7 days"
        # Bare years in prose are calendar numbers.
        if re.fullmatch(r"(19|20)\d{2}", shown):
            continue

        sentence = _sentence_span(masked, match.start(), match.end())
        citations = [int(c) for c in CITATION_RE.findall(sentence)]
        if not citations:
            violations.append(
                Violation(shown, None, "number has no [tc:N] citation")
            )
            continue
        unknown = [c for c in citations if c not in envelopes]
        if unknown:
            violations.append(
                Violation(
                    shown,
                    unknown[0],
                    f"citation [tc:{unknown[0]}] is not a tool call "
                    "in this run",
                )
            )
            continue

        value = Decimal(shown.rstrip("%x").replace(",", ""))
        if any(
            _matches(value, shown, leaves_by_call[c]) for c in citations
        ):
            continue
        if len(citations) >= 2 and _derived_matches(
            value, shown, [leaves_by_call[c] for c in citations]
        ):
            continue
        violations.append(
            Violation(
                shown,
                citations[0],
                "value does not appear in the cited tool result "
                "within rounding tolerance",
            )
        )
    return violations
