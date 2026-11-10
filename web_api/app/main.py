from __future__ import annotations

import asyncio
import json
import os
from contextlib import asynccontextmanager
from pathlib import Path
from uuid import UUID, uuid4

from fastapi import FastAPI, HTTPException, Request
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import StreamingResponse
from starlette.datastructures import UploadFile

from .domain import JobAcceptedResponse, JobStatus, JobStatusResponse, VoiceoverParseRequest
from .job_queue import DurableVoiceoverQueue, JobStore
from .voiceover_service import parse_voiceover

def configured_origins() -> list[str]:
    value = os.environ.get("CORS_ORIGINS", "http://localhost:5173,http://127.0.0.1:5173")
    return [origin.strip() for origin in value.split(",") if origin.strip()]


store = JobStore()
queue = DurableVoiceoverQueue(store, parse_voiceover)


@asynccontextmanager
async def lifespan(_: FastAPI):
    await queue.start()
    yield
    await queue.stop()


app = FastAPI(title="REA Studio Assembly API", version="1.0.0", lifespan=lifespan)
app.add_middleware(
    CORSMiddleware,
    allow_origins=configured_origins(),
    allow_credentials=False,
    allow_methods=["GET", "POST"],
    allow_headers=["Content-Type"],
)


@app.get("/health")
async def health() -> dict[str, str]:
    """Unauthenticated liveness endpoint for local development and deployment probes."""
    return {"status": "healthy", "service": "rea-studio-assembly-api"}


async def _request_from_http(request: Request) -> VoiceoverParseRequest:
    content_type = request.headers.get("content-type", "")
    if "multipart/form-data" not in content_type:
        try: return VoiceoverParseRequest.model_validate(await request.json())
        except Exception as error: raise HTTPException(422, detail=str(error)) from error
    form = await request.form()
    raw_metadata = form.get("metadata")
    if not isinstance(raw_metadata, str): raise HTTPException(422, detail="multipart requests require JSON `metadata`")
    try: payload = json.loads(raw_metadata)
    except json.JSONDecodeError as error: raise HTTPException(422, detail="metadata must be JSON") from error
    upload = form.get("audio_file")
    if not isinstance(upload, UploadFile) or not upload.filename: raise HTTPException(422, detail="multipart requests require `audio_file`")
    suffix = Path(upload.filename).suffix.lower()
    if suffix not in {".mp3", ".wav"}: raise HTTPException(422, detail="audio_file must be MP3 or WAV")
    destination = store.uploads / f"{uuid4()}{suffix}"
    with destination.open("wb") as target:
        while chunk := await upload.read(1024 * 1024): target.write(chunk)
    payload["audio_file_url"] = destination.as_uri()
    try: return VoiceoverParseRequest.model_validate(payload)
    except Exception as error:
        destination.unlink(missing_ok=True)
        raise HTTPException(422, detail=str(error)) from error


@app.post("/api/v1/jobs/voiceover/parse", status_code=202, response_model=JobAcceptedResponse)
async def enqueue_voiceover_parse(request: Request) -> JobAcceptedResponse:
    parsed = await _request_from_http(request)
    if parsed.audio_file_url is None: raise HTTPException(422, detail="audio_file_url is required for JSON requests")
    job_id = await queue.enqueue(parsed)
    return JobAcceptedResponse(job_id=job_id, status_url=f"/api/v1/jobs/voiceover/{job_id}")


@app.get("/api/v1/jobs/voiceover/{job_id}", response_model=JobStatusResponse)
async def voiceover_status(job_id: UUID) -> JobStatusResponse:
    status = await queue.status(job_id)
    if status is None: raise HTTPException(404, detail="job not found")
    return status


@app.get("/api/v1/jobs/voiceover/{job_id}/stream")
async def voiceover_status_stream(job_id: UUID) -> StreamingResponse:
    async def events():
        last = None
        while True:
            status = await queue.status(job_id)
            if status is None:
                yield "event: error\ndata: {\"detail\":\"job not found\"}\n\n"; return
            payload = status.model_dump_json()
            if payload != last:
                yield f"event: status\ndata: {payload}\n\n"; last = payload
            if status.status in {JobStatus.completed, JobStatus.failed}: return
            await asyncio.sleep(0.5)
    return StreamingResponse(events(), media_type="text/event-stream", headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"})
