from __future__ import annotations

import asyncio
import json
import os
from contextlib import asynccontextmanager
from pathlib import Path
from uuid import UUID, uuid4

sentry_dsn = os.environ.get("SENTRY_DSN_BACKEND")
if sentry_dsn:
    try:
        import sentry_sdk
        sentry_sdk.init(
            dsn=sentry_dsn,
            traces_sample_rate=float(os.environ.get("SENTRY_TRACES_SAMPLE_RATE", "1.0")),
            environment=os.environ.get("ENVIRONMENT", "production"),
            send_default_pii=False,
        )
    except Exception:
        pass

from fastapi import FastAPI, HTTPException, Request
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import StreamingResponse
from starlette.datastructures import UploadFile

from .domain import (
    ExportJobStatusResponse,
    ExportRequest,
    JobAcceptedResponse,
    JobStatus,
    JobStatusResponse,
    VoiceoverParseRequest,
)
from .job_queue import (
    DurableExportQueue,
    DurableVoiceoverQueue,
    JobStore,
    process_export,
)
from .voiceover_service import parse_voiceover

store = JobStore()
queue = DurableVoiceoverQueue(store, parse_voiceover)
export_queue = DurableExportQueue(store, process_export)


@asynccontextmanager
async def lifespan(_: FastAPI):
    await queue.start()
    await export_queue.start()
    yield
    await queue.stop()
    await export_queue.stop()


cors_origins_env = os.environ.get("CORS_ORIGINS")
allowed_origins = [orig.strip() for orig in cors_origins_env.split(",") if orig.strip()] if cors_origins_env else ["*"]

app = FastAPI(title="REA Studio Assembly API", version="1.0.0", lifespan=lifespan)
app.add_middleware(
    CORSMiddleware,
    allow_origins=allowed_origins,
    allow_credentials=False,
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.get("/health")
async def health_check():
    db_ok = False
    details: dict[str, str] = {}
    try:
        if store.database.exists():
            with store._connect() as connection:
                connection.execute("SELECT 1;").fetchone()
            db_ok = True
            details["database"] = "connected"
            details["database_file"] = str(store.database)
        else:
            details["database"] = "file_not_found"
            details["database_file"] = str(store.database)
    except Exception as error:
        details["database"] = f"error: {error}"

    payload = {
        "status": "healthy" if db_ok else "unhealthy",
        "service": "rea-studio-backend",
        "version": "1.0.0",
        "checks": details,
    }
    if not db_ok:
        raise HTTPException(status_code=503, detail=payload)
    return payload


async def _request_from_http(request: Request) -> VoiceoverParseRequest:
    content_type = request.headers.get("content-type", "")
    if "multipart/form-data" not in content_type:
        try:
            return VoiceoverParseRequest.model_validate(await request.json())
        except Exception as error:
            raise HTTPException(422, detail=str(error)) from error
    form = await request.form()
    raw_metadata = form.get("metadata")
    if not isinstance(raw_metadata, str):
        raise HTTPException(422, detail="multipart requests require JSON `metadata`")
    try:
        payload = json.loads(raw_metadata)
    except json.JSONDecodeError as error:
        raise HTTPException(422, detail="metadata must be JSON") from error
    upload = form.get("audio_file")
    if not isinstance(upload, UploadFile) or not upload.filename:
        raise HTTPException(422, detail="multipart requests require `audio_file`")
    suffix = Path(upload.filename).suffix.lower()
    if suffix not in {".mp3", ".wav"}:
        raise HTTPException(422, detail="audio_file must be MP3 or WAV")
    destination = store.uploads / f"{uuid4()}{suffix}"
    with destination.open("wb") as target:
        while chunk := await upload.read(1024 * 1024):
            target.write(chunk)
    payload["audio_file_url"] = destination.as_uri()
    try:
        return VoiceoverParseRequest.model_validate(payload)
    except Exception as error:
        destination.unlink(missing_ok=True)
        raise HTTPException(422, detail=str(error)) from error


@app.post("/api/v1/jobs/voiceover/parse", status_code=202, response_model=JobAcceptedResponse)
async def enqueue_voiceover_parse(request: Request) -> JobAcceptedResponse:
    parsed = await _request_from_http(request)
    if parsed.audio_file_url is None:
        raise HTTPException(422, detail="audio_file_url is required for JSON requests")
    job_id = await queue.enqueue(parsed)
    return JobAcceptedResponse(job_id=job_id, status_url=f"/api/v1/jobs/voiceover/{job_id}")


@app.get("/api/v1/jobs/voiceover/{job_id}", response_model=JobStatusResponse)
async def voiceover_status(job_id: UUID) -> JobStatusResponse:
    status = await queue.status(job_id)
    if status is None:
        raise HTTPException(404, detail="job not found")
    return status


@app.get("/api/v1/jobs/voiceover/{job_id}/stream")
async def voiceover_status_stream(job_id: UUID) -> StreamingResponse:
    async def events():
        last = None
        while True:
            status = await queue.status(job_id)
            if status is None:
                yield 'event: error\ndata: {"detail":"job not found"}\n\n'
                return
            payload = status.model_dump_json()
            if payload != last:
                yield f"event: status\ndata: {payload}\n\n"
                last = payload
            if status.status in {JobStatus.completed, JobStatus.failed}:
                return
            await asyncio.sleep(0.5)

    return StreamingResponse(
        events(),
        media_type="text/event-stream",
        headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"},
    )


# --- Export Endpoints ---


@app.post("/api/v1/jobs/export", status_code=202, response_model=JobAcceptedResponse)
async def enqueue_export(request: ExportRequest) -> JobAcceptedResponse:
    job_id = await export_queue.enqueue(request)
    return JobAcceptedResponse(job_id=job_id, status_url=f"/api/v1/jobs/export/{job_id}")


@app.get("/api/v1/jobs/export/{job_id}", response_model=ExportJobStatusResponse)
async def export_status(job_id: UUID) -> ExportJobStatusResponse:
    status = await export_queue.status(job_id)
    if status is None:
        raise HTTPException(404, detail="job not found")
    return status


@app.get("/api/v1/jobs/export/{job_id}/stream")
async def export_status_stream(job_id: UUID) -> StreamingResponse:
    async def events():
        last = None
        while True:
            status = await export_queue.status(job_id)
            if status is None:
                yield 'event: error\ndata: {"detail":"job not found"}\n\n'
                return
            payload = status.model_dump_json()
            if payload != last:
                yield f"event: status\ndata: {payload}\n\n"
                last = payload
            if status.status in {JobStatus.completed, JobStatus.failed}:
                return
            await asyncio.sleep(0.3)

    return StreamingResponse(
        events(),
        media_type="text/event-stream",
        headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"},
    )
