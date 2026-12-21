"""HTTP surface: health, generate envelope, validation, log secrecy."""

from __future__ import annotations

import asyncio
import logging

import httpx
import pytest
from conftest import FakeMcpFactory
from fastapi.testclient import TestClient

from app.config import Settings
from app.llm import FakeLlmClient, OpenAiCompatibleLlmClient
from app.main import create_app

BODY = {
    "reportId": "r1",
    "prompt": "Summarize performance",
    "from": "2026-11-21",
    "to": "2026-12-20",
    "reportToken": "report-token-secret",
    "correlationId": "corr-1",
}


def client(settings, factory=None):
    return TestClient(
        create_app(settings, FakeLlmClient(), factory or FakeMcpFactory())
    )


def test_health_live(settings):
    response = client(settings).get("/health/live")
    assert response.status_code == 200
    assert response.json() == {"status": "live"}


def test_generate_completed_envelope(settings):
    response = client(settings).post("/generate", json=BODY)
    assert response.status_code == 200
    body = response.json()
    assert body["status"] == "Completed"
    assert "123767.12" in body["contentMarkdown"]
    assert body["modelName"] == "fake-llm"
    assert body["promptVersion"] == "report-v1"
    assert body["citations"]
    assert len(body["toolCalls"]) == 4
    assert "report-token-secret" not in response.text


def test_generate_failed_is_200_domain_outcome(settings):
    body = {**BODY, "prompt": "[fake:invented] summarize"}
    response = client(settings).post("/generate", json=body)
    assert response.status_code == 200
    assert response.json()["status"] == "Failed"
    assert response.json()["violations"]


def test_validation_errors_problem_shaped(settings):
    response = client(settings).post(
        "/generate", json={**BODY, "from": "21-11-2026"}
    )
    assert response.status_code == 400
    assert response.json()["code"] == "validation.failed"

    response = client(settings).post(
        "/generate", json={**BODY, "from": "2026-12-20", "to": "2026-11-21"}
    )
    assert response.status_code == 400


def test_token_and_key_never_logged(settings, caplog):
    factory = FakeMcpFactory()
    with caplog.at_level(logging.INFO, logger="adpilot.ai"):
        response = client(settings, factory).post("/generate", json=BODY)
    assert response.status_code == 200
    assert "report-token-secret" not in caplog.text


def test_real_provider_requires_key_and_model():
    with pytest.raises(RuntimeError, match="LLM_API_KEY"):
        Settings(llm_provider="openai-compatible").validate()
    with pytest.raises(RuntimeError, match="LLM_MODEL"):
        Settings(
            llm_provider="openai-compatible", llm_api_key="k"
        ).validate()


def test_openai_compatible_adapter_parses_tool_calls():
    def handler(request: httpx.Request) -> httpx.Response:
        assert request.headers["Authorization"] == "Bearer test-key"
        return httpx.Response(
            200,
            json={
                "choices": [
                    {
                        "message": {
                            "content": None,
                            "tool_calls": [
                                {
                                    "id": "c1",
                                    "function": {
                                        "name": "get_performance_summary",
                                        "arguments": '{"dateFrom": "2026-11-21"}',
                                    },
                                }
                            ],
                        }
                    }
                ],
                "usage": {"total_tokens": 42},
            },
        )

    settings = Settings(
        llm_provider="openai-compatible",
        llm_api_key="test-key",
        llm_model="test-model",
        llm_base_url="https://llm.test/v1",
    )
    llm = OpenAiCompatibleLlmClient(
        settings, transport=httpx.MockTransport(handler)
    )
    response = asyncio.run(
        llm.complete(
            [{"role": "user", "content": "hi"}],
            [{"name": "get_performance_summary", "inputSchema": {}}],
        )
    )
    assert response.tool_calls[0].name == "get_performance_summary"
    assert response.tool_calls[0].arguments == {"dateFrom": "2026-11-21"}
    assert response.usage_tokens == 42
    assert llm.model_name == "test-model"
