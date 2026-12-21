"""Validator matrix (FR-6.4): exact, rounded, grouped, percent,
derived, invented, uncited, wrong citation, calendar exempt."""

from conftest import envelope, summary_data

from app.validator import validate_draft

ENVELOPES = {1: envelope(1, summary_data()), 2: envelope(2, {"campaigns": []}, 0)}


def test_exact_cited_value_passes():
    assert validate_draft("Spend was INR 123767.12 [tc:1].", ENVELOPES) == []


def test_grouped_and_rounded_within_tolerance():
    assert validate_draft("Spend was INR 123,767 [tc:1].", ENVELOPES) == []
    assert validate_draft("Spend was INR 123767.1 [tc:1].", ENVELOPES) == []


def test_percent_and_multiplier():
    assert validate_draft("CTR was 2.50% [tc:1].", ENVELOPES) == []
    assert validate_draft("ROAS was 3.64x [tc:1].", ENVELOPES) == []


def test_invented_number_rejected():
    violations = validate_draft("Spend was INR 987654.32 [tc:1].", ENVELOPES)
    assert len(violations) == 1
    assert violations[0].number == "987654.32"


def test_uncited_number_rejected():
    violations = validate_draft("Spend was INR 123767.12.", ENVELOPES)
    assert len(violations) == 1
    assert violations[0].citation is None


def test_wrong_citation_rejected():
    violations = validate_draft("Spend was INR 123767.12 [tc:2].", ENVELOPES)
    assert len(violations) == 1


def test_unknown_citation_rejected():
    violations = validate_draft("Spend was INR 123767.12 [tc:9].", ENVELOPES)
    assert len(violations) == 1
    assert "not a tool call" in violations[0].reason


def test_calendar_numbers_exempt():
    draft = "Over 30 days ending 2026-12-20, spend held [tc:1]."
    # No figure besides calendar numbers.
    assert validate_draft(draft, ENVELOPES) == []


def test_derived_percentage_change_both_inputs_cited():
    env = {
        1: envelope(1, {"totals": {"spend": {"value": "120.00"}}}),
        2: envelope(2, {"totals": {"spend": {"value": "100.00"}}}),
    }
    draft = "Spend rose 20.00% [tc:1] [tc:2]."
    assert validate_draft(draft, env) == []


def test_derived_wrong_value_rejected():
    env = {
        1: envelope(1, {"totals": {"spend": {"value": "120.00"}}}),
        2: envelope(2, {"totals": {"spend": {"value": "100.00"}}}),
    }
    violations = validate_draft("Spend rose 55.00% [tc:1] [tc:2].", env)
    assert len(violations) == 1


def test_invented_recommendation_id_rejected():
    draft = (
        "Recommendation 99999999-9999-9999-9999-999999999999: "
        "move INR 123767.12 [tc:1]."
    )
    violations = validate_draft(draft, ENVELOPES)
    assert any("recommendation id" in v.reason for v in violations)


def test_returned_recommendation_id_passes():
    rec_id = "22222222-2222-2222-2222-222222222222"
    env = {
        1: envelope(
            1,
            {
                "recommendations": [
                    {"id": rec_id, "amount": "5000.00"}
                ]
            },
        )
    }
    draft = f"Recommendation {rec_id}: move INR 5000.00 [tc:1]."
    assert validate_draft(draft, env) == []
