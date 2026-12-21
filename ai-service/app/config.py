"""Environment configuration. Secrets come from env only, never logged."""

from __future__ import annotations

import os
from dataclasses import dataclass


@dataclass(frozen=True)
class Settings:
    mcp_base_url: str = "http://mcp:8080/mcp"
    llm_provider: str = "fake"  # fake | openai-compatible
    llm_api_key: str = ""
    llm_model: str = ""
    llm_base_url: str = "https://api.openai.com/v1"
    total_deadline_seconds: float = 120.0
    llm_timeout_seconds: float = 60.0
    mcp_timeout_seconds: float = 15.0
    max_tool_calls: int = 8
    token_budget: int = 20_000
    # T16 simulator caller auth (design §9): dedicated service token
    # for /internal/simulations/* only, never logged or echoed.
    service_token: str = ""
    environment: str = "Development"

    @property
    def is_fake(self) -> bool:
        return self.llm_provider == "fake"

    @classmethod
    def from_env(cls) -> "Settings":
        settings = cls(
            mcp_base_url=os.environ.get("MCP_BASE_URL", cls.mcp_base_url),
            llm_provider=os.environ.get("LLM_PROVIDER", "fake").strip().lower(),
            llm_api_key=os.environ.get("LLM_API_KEY", ""),
            llm_model=os.environ.get("LLM_MODEL", ""),
            llm_base_url=os.environ.get("LLM_BASE_URL", cls.llm_base_url),
            service_token=os.environ.get("AI_SERVICE_TOKEN", ""),
            environment=os.environ.get(
                "AI_SERVICE_ENVIRONMENT", "Development"
            ),
        )
        settings.validate()
        return settings

    def validate(self) -> None:
        if self.llm_provider not in ("fake", "openai-compatible"):
            raise RuntimeError(
                f"LLM_PROVIDER must be 'fake' or 'openai-compatible', "
                f"got {self.llm_provider!r}"
            )
        if not self.is_fake:
            if not self.llm_api_key:
                raise RuntimeError(
                    "LLM_API_KEY is required when LLM_PROVIDER is not fake"
                )
            if not self.llm_model:
                raise RuntimeError(
                    "LLM_MODEL is required when LLM_PROVIDER is not fake"
                )
        if (
            self.environment.strip().lower() != "development"
            and not self.service_token
        ):
            raise RuntimeError(
                "AI_SERVICE_TOKEN is required outside Development "
                "(T16 simulator caller auth)"
            )
