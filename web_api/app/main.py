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

from fastapi import FastAPI, File, HTTPException, Request, UploadFile as FastAPIUploadFile
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import FileResponse, StreamingResponse
from starlette.datastructures import UploadFile

from .domain import (
    ExportJobStatusResponse,
    ExportRequest,
    EditorAssetResponse,
    EditorJobStatus,
    EditorExportJobStatusResponse,
    EditorExportRequest,
    EditorMediaType,
    JobAcceptedResponse,
    JobStatus,
    JobStatusResponse,
    VoiceoverParseRequest,
)
from .job_queue import (
    DurableEditorExportQueue,
    DurableExportQueue,
    DurableVoiceoverQueue,
    JobStore,
    process_export,
)
from .editor_render import probe_asset_audio, resolve_ffmpeg
from .voiceover_service import parse_voiceover, resolve_ffprobe, resolve_voiceover_source

store = JobStore()
queue = DurableVoiceoverQueue(
    store,
    lambda job_id, request, progress: parse_voiceover(job_id, request, progress, store.uploads),
)
export_queue = DurableExportQueue(
    store,
    lambda job_id, request, progress: process_export(
        job_id, request, progress, store.editor_outputs, store.uploads
    ),
)
editor_export_queue = DurableEditorExportQueue(store)


@asynccontextmanager
async def lifespan(_: FastAPI):
    await queue.start()
    await export_queue.start()
    await editor_export_queue.start()
    yield
    await queue.stop()
    await export_queue.stop()
    await editor_export_queue.stop()


def configured_origins() -> list[str]:
    value = os.environ.get("CORS_ORIGINS", "http://localhost:5173,http://127.0.0.1:5173")
    return [origin.strip() for origin in value.split(",") if origin.strip()]

app = FastAPI(title="BlackTrim API", version="1.0.0", lifespan=lifespan)
app.add_middleware(
    CORSMiddleware,
    allow_origins=configured_origins(),
    allow_credentials=False,
    allow_methods=["GET", "POST"],
    allow_headers=["Content-Type"],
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
        "service": "blacktrim-backend",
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
    try:
        source = resolve_voiceover_source(parsed.audio_file_url, store.uploads)
    except ValueError as error:
        raise HTTPException(422, detail=str(error)) from error
    if source.suffix.lower() == ".mp3":
        try:
            resolve_ffprobe()
        except RuntimeError as error:
            raise HTTPException(503, detail=str(error)) from error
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


async def _export_request_from_http(request: Request) -> ExportRequest:
    audio_path: Path | None = None
    content_type = request.headers.get("content-type", "")
    if "multipart/form-data" not in content_type:
        try:
            payload = await request.json()
            if isinstance(payload, dict):
                # Server-local file paths are never accepted from JSON clients.
                payload.pop("audio_file_url", None)
            return ExportRequest.model_validate(payload)
        except Exception as error:
            raise HTTPException(422, detail=f"Invalid export request: {error}") from error

    form = await request.form()
    raw_metadata = form.get("metadata")
    if not isinstance(raw_metadata, str):
        raise HTTPException(422, detail="Multipart exports require JSON `metadata`.")
    try:
        payload = json.loads(raw_metadata)
    except json.JSONDecodeError as error:
        raise HTTPException(422, detail="Export metadata must be valid JSON.") from error
    if not isinstance(payload, dict):
        raise HTTPException(422, detail="Export metadata must be a JSON object.")

    upload = form.get("audio_file")
    try:
        if isinstance(upload, UploadFile) and upload.filename:
            suffix = Path(upload.filename).suffix.lower()
            if suffix not in {".mp3", ".wav"}:
                raise HTTPException(415, detail="Narration audio must be an MP3 or WAV file.")
            audio_path = store.uploads / f"{uuid4()}{suffix}"
            size_bytes = 0
            with audio_path.open("wb") as target:
                while chunk := await upload.read(1024 * 1024):
                    size_bytes += len(chunk)
                    if size_bytes > 1024 * 1024 * 1024:
                        raise HTTPException(413, detail="Narration uploads are limited to 1 GiB.")
                    await asyncio.to_thread(target.write, chunk)
            if size_bytes == 0:
                raise HTTPException(422, detail="The narration audio file is empty.")
            payload["audio_file_url"] = audio_path.as_uri()
        else:
            payload.pop("audio_file_url", None)
        return ExportRequest.model_validate(payload)
    except HTTPException:
        if audio_path:
            audio_path.unlink(missing_ok=True)
        raise
    except Exception as error:
        if audio_path:
            audio_path.unlink(missing_ok=True)
        raise HTTPException(422, detail=f"Invalid export request: {error}") from error
    finally:
        if isinstance(upload, UploadFile):
            await upload.close()


@app.post("/api/v1/jobs/export", status_code=202, response_model=JobAcceptedResponse)
async def enqueue_export(request: Request) -> JobAcceptedResponse:
    export_request = await _export_request_from_http(request)
    try:
        resolve_ffmpeg()
    except RuntimeError as error:
        raise HTTPException(503, detail=str(error)) from error
    job_id = await export_queue.enqueue(export_request)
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


@app.get("/api/v1/jobs/export/{job_id}/download")
async def download_assembly_export(job_id: UUID) -> FileResponse:
    status = await export_queue.status(job_id)
    if status is None:
        raise HTTPException(404, detail="Export job not found.")
    if status.status != JobStatus.completed or status.result is None:
        raise HTTPException(409, detail="The export is not ready for download.")
    output_path = store.editor_outputs / f"{job_id}.mp4"
    if not output_path.is_file():
        raise HTTPException(410, detail="The rendered MP4 is no longer available. Run the export again.")
    return FileResponse(
        output_path,
        media_type="video/mp4",
        filename=status.result.file_name,
        headers={"Cache-Control": "private, no-store"},
    )


# --- Browser Timeline Editor FFmpeg Pipeline ---

EDITOR_ASSET_SUFFIXES: dict[str, EditorMediaType] = {
    ".mp4": EditorMediaType.video,
    ".mov": EditorMediaType.video,
    ".webm": EditorMediaType.video,
    ".mkv": EditorMediaType.video,
    ".m4v": EditorMediaType.video,
    ".avi": EditorMediaType.video,
    ".png": EditorMediaType.image,
    ".jpg": EditorMediaType.image,
    ".jpeg": EditorMediaType.image,
    ".webp": EditorMediaType.image,
    ".bmp": EditorMediaType.image,
    ".mp3": EditorMediaType.audio,
    ".wav": EditorMediaType.audio,
    ".m4a": EditorMediaType.audio,
    ".aac": EditorMediaType.audio,
    ".ogg": EditorMediaType.audio,
    ".flac": EditorMediaType.audio,
}
MAX_EDITOR_ASSET_BYTES = 1024 * 1024 * 1024


@app.post("/api/v1/editor/assets", status_code=201, response_model=EditorAssetResponse)
async def upload_editor_asset(file: FastAPIUploadFile = File(...)) -> EditorAssetResponse:
    if not file.filename:
        raise HTTPException(422, detail="An uploaded filename is required.")
    safe_name = file.filename.replace("\\", "/").split("/")[-1].strip()
    suffix = Path(safe_name).suffix.lower()
    media_type = EDITOR_ASSET_SUFFIXES.get(suffix)
    if not media_type:
        raise HTTPException(415, detail="Upload a supported video, image, or audio file.")

    asset_id = uuid4()
    destination = store.editor_uploads / f"{asset_id}{suffix}"
    size_bytes = 0
    try:
        with destination.open("wb") as target:
            while chunk := await file.read(1024 * 1024):
                size_bytes += len(chunk)
                if size_bytes > MAX_EDITOR_ASSET_BYTES:
                    raise HTTPException(413, detail="Editor media uploads are limited to 1 GiB per file.")
                await asyncio.to_thread(target.write, chunk)
        if size_bytes == 0:
            raise HTTPException(422, detail="The uploaded media file is empty.")

        has_audio = await asyncio.to_thread(probe_asset_audio, destination, media_type)
        return await asyncio.to_thread(
            store.register_editor_asset,
            asset_id,
            safe_name,
            media_type,
            size_bytes,
            destination,
            has_audio,
        )
    except Exception:
        destination.unlink(missing_ok=True)
        raise
    finally:
        await file.close()


@app.post("/api/v1/editor/export", status_code=202, response_model=JobAcceptedResponse)
async def enqueue_editor_export(request: EditorExportRequest) -> JobAcceptedResponse:
    try:
        resolve_ffmpeg()
    except RuntimeError as error:
        raise HTTPException(status_code=503, detail=str(error)) from error

    for track in request.tracks:
        for clip in track.clips:
            asset = await asyncio.to_thread(store.get_editor_asset, clip.asset_id)
            if not asset:
                raise HTTPException(422, detail=f"Uploaded asset {clip.asset_id} was not found.")
            if track.lane == "audio" and asset["media_type"] != EditorMediaType.audio:
                raise HTTPException(422, detail=f"Clip {clip.clip_id} is not an audio asset.")
            if track.lane == "visual" and asset["media_type"] == EditorMediaType.audio:
                raise HTTPException(422, detail=f"Clip {clip.clip_id} is an audio asset on a visual track.")

    job_id = await editor_export_queue.enqueue(request)
    return JobAcceptedResponse(job_id=job_id, status_url=f"/api/v1/jobs/{job_id}")


@app.get("/api/v1/jobs/{job_id}", response_model=EditorExportJobStatusResponse)
async def editor_export_status(job_id: UUID) -> EditorExportJobStatusResponse:
    status = await editor_export_queue.status(job_id)
    if status is None:
        raise HTTPException(404, detail="Editor export job not found.")
    return status


@app.get("/api/v1/jobs/{job_id}/stream")
async def editor_export_status_stream(job_id: UUID) -> StreamingResponse:
    async def events():
        last = None
        while True:
            status = await editor_export_queue.status(job_id)
            if status is None:
                yield 'event: error\ndata: {"detail":"Editor export job not found."}\n\n'
                return
            payload = status.model_dump_json()
            if payload != last:
                yield f"event: status\ndata: {payload}\n\n"
                last = payload
            if status.status in {EditorJobStatus.completed, EditorJobStatus.failed, EditorJobStatus.cancelled}:
                return
            await asyncio.sleep(0.35)

    return StreamingResponse(
        events(),
        media_type="text/event-stream",
        headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"},
    )


@app.post("/api/v1/jobs/{job_id}/cancel", response_model=EditorExportJobStatusResponse)
async def cancel_editor_export(job_id: UUID) -> EditorExportJobStatusResponse:
    status = await editor_export_queue.cancel(job_id)
    if status is None:
        raise HTTPException(404, detail="Editor export job not found.")
    return status


@app.get("/api/v1/jobs/{job_id}/download")
async def download_editor_export(job_id: UUID) -> FileResponse:
    status = await editor_export_queue.status(job_id)
    if status is None:
        raise HTTPException(404, detail="Editor export job not found.")
    if status.status != JobStatus.completed or status.result is None:
        raise HTTPException(409, detail="The editor export is not ready for download.")
    output_path = store.editor_outputs / f"{job_id}.mp4"
    if not output_path.is_file():
        raise HTTPException(410, detail="The rendered file is no longer available.")
    return FileResponse(
        output_path,
        media_type="video/mp4",
        filename=status.result.file_name,
        headers={"Cache-Control": "private, no-store"},
    )
