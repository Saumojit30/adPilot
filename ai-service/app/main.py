"""FastAPI app: POST /generate + GET /health/live (T13 design §1).

Failed generation is a 200 domain outcome; transport/shape errors
are 4xx problem-shaped JSON. The report token and LLM key are never
logged, echoed, or stored.
"""

from __future__ import annotations

import json
import logging
import re
import sys
import uuid
from datetime import date

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field, field_validator

from .config import Settings
from .generator import GenerateRequest, ReportGenerator
from .llm import LlmClient, build_llm_client
from .mcp_client import McpClientFactory, SdkMcpClientFactory

logger = logging.getLogger("adpilot.ai")


class _JsonFormatter(logging.Formatter):
    def format(self, record: logging.LogRecord) -> str:
        return json.dumps(
            {
                "level": record.levelname,
                "logger": record.name,
                "message": record.getMessage(),
            }
        )


def _configure_logging() -> None:
    handler = logging.StreamHandler(sys.stdout)
    handler.setFormatter(_JsonFormatter())
    root = logging.getLogger("adpilot.ai")
    root.handlers = [handler]
    root.setLevel(logging.INFO)
    root.propagate = False


class GenerateBody(BaseModel):
    reportId: str = Field(min_length=1, max_length=100)
    prompt: str = Field(min_length=1, max_length=4000)
    dateFrom: str = Field(alias="from")
    dateTo: str = Field(alias="to")
    reportToken: str = Field(min_length=1)
    correlationId: str = ""

    model_config = {"populate_by_name": True}

    @field_validator("dateFrom", "dateTo")
    @classmethod
    def _iso_date(cls, value: str) -> str:
        if not re.fullmatch(r"\d{4}-\d{2}-\d{2}", value):
            raise ValueError("date must be yyyy-MM-dd")
        date.fromisoformat(value)
        return value


def create_app(
    settings: Settings | None = None,
    llm: LlmClient | None = None,
    mcp_factory: McpClientFactory | None = None,
) -> FastAPI:
    _configure_logging()
    settings = settings or Settings.from_env()
    settings.validate()
    generator = ReportGenerator(
        settings,
        llm or build_llm_client(settings),
        mcp_factory
        or SdkMcpClientFactory(
            settings.mcp_base_url, settings.mcp_timeout_seconds
        ),
    )
    app = FastAPI(title="AdPilot AI service", version="0.1.0")

    @app.exception_handler(RequestValidationError)
    async def validation_handler(_request: Request, exc: RequestValidationError):
        return JSONResponse(
            status_code=400,
            content={
                "type": "about:blank",
                "title": "Validation failed",
                "status": 400,
                "code": "validation.failed",
                "errors": [
                    {"field": ".".join(str(p) for p in e["loc"]), "message": e["msg"]}
                    for e in exc.errors()
                ],
            },
        )

    @app.get("/health/live")
    async def health_live():
        return {"status": "live"}

    @app.post("/generate")
    async def generate(body: GenerateBody):
        if body.dateFrom > body.dateTo:
            return JSONResponse(
                status_code=400,
                content={
                    "type": "about:blank",
                    "title": "Validation failed",
                    "status": 400,
                    "code": "validation.failed",
                    "errors": [
                        {"field": "from", "message": "from must be <= to"}
                    ],
                },
            )
        correlation_id = body.correlationId or str(uuid.uuid4())
        logger.info(
            "generate started reportId=%s correlationId=%s",
            body.reportId,
            correlation_id,
        )
        result = await generator.generate(
            GenerateRequest(
                report_id=body.reportId,
                prompt=body.prompt,
                date_from=body.dateFrom,
                date_to=body.dateTo,
                report_token=body.reportToken,
                correlation_id=correlation_id,
            )
        )
        return result.as_dict()

    return app


app = create_app()
