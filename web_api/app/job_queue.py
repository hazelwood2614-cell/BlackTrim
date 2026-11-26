"""SQLite-backed queue. State is the source of truth; asyncio merely wakes this process's worker."""

from __future__ import annotations

import asyncio
import json
import os
import sqlite3
import time
from collections.abc import Callable
from pathlib import Path
from uuid import UUID, uuid4

from .domain import (
    EditorAssetResponse,
    EditorJobStatus,
    EditorExportJobStatusResponse,
    EditorExportRequest,
    EditorExportResult,
    EditorMediaType,
    ExportJobStatusResponse,
    ExportRequest,
    ExportResult,
    JobStatus,
    JobStatusResponse,
    VoiceoverParseRequest,
    VoiceoverParseResult,
)
from .editor_render import RenderAsset, run_ffmpeg_render


def application_data_dir() -> Path:
    root = os.environ.get("REA_STUDIO_DATA_DIR")
    if root:
        return Path(root)
    return Path(os.environ.get("LOCALAPPDATA", Path.home())) / "BlackTrim" / "web-api"


class JobStore:
    def __init__(self, root: Path | None = None) -> None:
        database_url = os.environ.get("DATABASE_URL")
        if database_url:
            if database_url.startswith("sqlite:////"):
                self.database = Path("/" + database_url.removeprefix("sqlite:////").lstrip("/"))
            elif database_url.startswith("sqlite:///"):
                self.database = Path(database_url.removeprefix("sqlite:///"))
            elif database_url.startswith("sqlite://"):
                self.database = Path(database_url.removeprefix("sqlite://"))
            else:
                self.database = Path(database_url)
            self.root = root or self.database.parent
        else:
            self.root = root or application_data_dir()
            self.database = self.root / "voiceover-jobs.sqlite3"

        self.root.mkdir(parents=True, exist_ok=True)
        self.database.parent.mkdir(parents=True, exist_ok=True)
        self.uploads = self.root / "uploads"
        self.uploads.mkdir(parents=True, exist_ok=True)
        configured_editor_root = os.environ.get("REA_EDITOR_JOBS_DIR")
        if configured_editor_root:
            self.editor_runtime = Path(configured_editor_root)
        elif root is not None or os.environ.get("REA_STUDIO_DATA_DIR"):
            self.editor_runtime = self.root / "editor-runtime"
        elif os.environ.get("DATABASE_URL"):
            self.editor_runtime = self.database.parent / "editor-runtime"
        else:
            self.editor_runtime = Path(__file__).resolve().parent.parent / ".runtime_jobs"
        self.editor_uploads = self.editor_runtime / "assets"
        self.editor_outputs = self.editor_runtime / "outputs"
        self.editor_uploads.mkdir(parents=True, exist_ok=True)
        self.editor_outputs.mkdir(parents=True, exist_ok=True)
        with self._connect() as connection:
            connection.execute("""
                CREATE TABLE IF NOT EXISTS voiceover_jobs (
                    job_id TEXT PRIMARY KEY, request_json TEXT NOT NULL, status TEXT NOT NULL,
                    progress REAL NOT NULL, current_step TEXT NOT NULL, error_message TEXT,
                    result_json TEXT, revision INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    updated_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                )
            """)
            connection.execute("""
                CREATE TABLE IF NOT EXISTS export_jobs (
                    job_id TEXT PRIMARY KEY, request_json TEXT NOT NULL, status TEXT NOT NULL,
                    progress REAL NOT NULL, current_step TEXT NOT NULL, error_message TEXT,
                    result_json TEXT, revision INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    updated_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                )
            """)
            connection.execute("""
                CREATE TABLE IF NOT EXISTS editor_assets (
                    asset_id TEXT PRIMARY KEY, file_name TEXT NOT NULL, media_type TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL, file_path TEXT NOT NULL, has_audio INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                )
            """)
            connection.execute("""
                CREATE TABLE IF NOT EXISTS editor_export_jobs (
                    job_id TEXT PRIMARY KEY, request_json TEXT NOT NULL, status TEXT NOT NULL,
                    progress REAL NOT NULL, current_step TEXT NOT NULL, error_message TEXT,
                    result_json TEXT, cancel_requested INTEGER NOT NULL DEFAULT 0,
                    revision INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    updated_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                )
            """)

    def _connect(self) -> sqlite3.Connection:
        connection = sqlite3.connect(self.database)
        connection.row_factory = sqlite3.Row
        return connection

    # --- Voiceover Job Queue Operations ---

    def create(self, request: VoiceoverParseRequest) -> UUID:
        job_id = uuid4()
        with self._connect() as connection:
            connection.execute(
                "INSERT INTO voiceover_jobs(job_id, request_json, status, progress, current_step) VALUES (?, ?, ?, 0, ?)",
                (str(job_id), request.model_dump_json(), JobStatus.queued.value, "Queued for server-side processing"),
            )
        return job_id

    def get(self, job_id: UUID) -> JobStatusResponse | None:
        with self._connect() as connection:
            row = connection.execute("SELECT * FROM voiceover_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        return self._status(row) if row else None

    def request_for(self, job_id: UUID) -> VoiceoverParseRequest:
        with self._connect() as connection:
            row = connection.execute("SELECT request_json FROM voiceover_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        if not row:
            raise KeyError(job_id)
        return VoiceoverParseRequest.model_validate_json(row["request_json"])

    def pending_ids(self) -> list[UUID]:
        with self._connect() as connection:
            connection.execute(
                "UPDATE voiceover_jobs SET status = ?, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE status = ?",
                (JobStatus.queued.value, "Recovered after API restart", JobStatus.processing.value),
            )
            rows = connection.execute(
                "SELECT job_id FROM voiceover_jobs WHERE status = ? ORDER BY created_utc",
                (JobStatus.queued.value,),
            ).fetchall()
        return [UUID(row["job_id"]) for row in rows]

    def claim(self, job_id: UUID) -> bool:
        with self._connect() as connection:
            result = connection.execute(
                "UPDATE voiceover_jobs SET status = ?, progress = 1, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ? AND status = ?",
                (JobStatus.processing.value, "Preparing voiceover analysis", str(job_id), JobStatus.queued.value),
            )
        return result.rowcount == 1

    def progress(self, job_id: UUID, value: float, step: str) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE voiceover_jobs SET progress = ?, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ? AND status = ?",
                (max(0, min(99.9, value)), step, str(job_id), JobStatus.processing.value),
            )

    def complete(self, job_id: UUID, result: VoiceoverParseResult) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE voiceover_jobs SET status = ?, progress = 100, current_step = ?, result_json = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ?",
                (JobStatus.completed.value, "Timeline markers ready", result.model_dump_json(), str(job_id)),
            )

    def fail(self, job_id: UUID, error: str) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE voiceover_jobs SET status = ?, current_step = ?, error_message = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ?",
                (JobStatus.failed.value, "Processing failed", error[:4000], str(job_id)),
            )

    @staticmethod
    def _status(row: sqlite3.Row) -> JobStatusResponse:
        result = VoiceoverParseResult.model_validate_json(row["result_json"]) if row["result_json"] else None
        return JobStatusResponse(
            job_id=UUID(row["job_id"]),
            status=JobStatus(row["status"]),
            progress_percentage=row["progress"],
            current_step=row["current_step"],
            error_message=row["error_message"],
            result=result,
        )

    # --- Export Job Queue Operations ---

    def create_export(self, request: ExportRequest) -> UUID:
        job_id = uuid4()
        with self._connect() as connection:
            connection.execute(
                "INSERT INTO export_jobs(job_id, request_json, status, progress, current_step) VALUES (?, ?, ?, 0, ?)",
                (str(job_id), request.model_dump_json(), JobStatus.queued.value, "Queued for rendering"),
            )
        return job_id

    def get_export(self, job_id: UUID) -> ExportJobStatusResponse | None:
        with self._connect() as connection:
            row = connection.execute("SELECT * FROM export_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        return self._export_status(row) if row else None

    def request_for_export(self, job_id: UUID) -> ExportRequest:
        with self._connect() as connection:
            row = connection.execute("SELECT request_json FROM export_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        if not row:
            raise KeyError(job_id)
        return ExportRequest.model_validate_json(row["request_json"])

    def pending_export_ids(self) -> list[UUID]:
        with self._connect() as connection:
            connection.execute(
                "UPDATE export_jobs SET status = ?, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE status = ?",
                (JobStatus.queued.value, "Recovered after API restart", JobStatus.processing.value),
            )
            rows = connection.execute(
                "SELECT job_id FROM export_jobs WHERE status = ? ORDER BY created_utc",
                (JobStatus.queued.value,),
            ).fetchall()
        return [UUID(row["job_id"]) for row in rows]

    def claim_export(self, job_id: UUID) -> bool:
        with self._connect() as connection:
            result = connection.execute(
                "UPDATE export_jobs SET status = ?, progress = 1, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ? AND status = ?",
                (JobStatus.processing.value, "Initializing render pipeline", str(job_id), JobStatus.queued.value),
            )
        return result.rowcount == 1

    def progress_export(self, job_id: UUID, value: float, step: str) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE export_jobs SET progress = ?, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ? AND status = ?",
                (max(0, min(99.9, value)), step, str(job_id), JobStatus.processing.value),
            )

    def complete_export(self, job_id: UUID, result: ExportResult) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE export_jobs SET status = ?, progress = 100, current_step = ?, result_json = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ?",
                (JobStatus.completed.value, "Render finished", result.model_dump_json(), str(job_id)),
            )

    def fail_export(self, job_id: UUID, error: str) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE export_jobs SET status = ?, current_step = ?, error_message = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ?",
                (JobStatus.failed.value, "Export failed", error[:4000], str(job_id)),
            )

    @staticmethod
    def _export_status(row: sqlite3.Row) -> ExportJobStatusResponse:
        result = ExportResult.model_validate_json(row["result_json"]) if row["result_json"] else None
        return ExportJobStatusResponse(
            job_id=UUID(row["job_id"]),
            status=JobStatus(row["status"]),
            progress_percentage=row["progress"],
            current_step=row["current_step"],
            error_message=row["error_message"],
            result=result,
        )

    # --- Browser Editor Assets and FFmpeg Export Jobs ---

    def register_editor_asset(
        self,
        asset_id: UUID,
        file_name: str,
        media_type: EditorMediaType,
        size_bytes: int,
        file_path: Path,
        has_audio: bool,
    ) -> EditorAssetResponse:
        with self._connect() as connection:
            connection.execute(
                "INSERT INTO editor_assets(asset_id, file_name, media_type, size_bytes, file_path, has_audio) VALUES (?, ?, ?, ?, ?, ?)",
                (str(asset_id), file_name, media_type.value, size_bytes, str(file_path), int(has_audio)),
            )
        return EditorAssetResponse(
            asset_id=asset_id,
            file_name=file_name,
            media_type=media_type,
            size_bytes=size_bytes,
        )

    def get_editor_asset(self, asset_id: UUID) -> dict[str, object] | None:
        with self._connect() as connection:
            row = connection.execute("SELECT * FROM editor_assets WHERE asset_id = ?", (str(asset_id),)).fetchone()
        if not row:
            return None
        return {
            "asset_id": UUID(row["asset_id"]),
            "file_name": row["file_name"],
            "media_type": EditorMediaType(row["media_type"]),
            "size_bytes": row["size_bytes"],
            "file_path": Path(row["file_path"]),
            "has_audio": bool(row["has_audio"]),
        }

    def create_editor_export(self, request: EditorExportRequest) -> UUID:
        job_id = uuid4()
        with self._connect() as connection:
            connection.execute(
                "INSERT INTO editor_export_jobs(job_id, request_json, status, progress, current_step) VALUES (?, ?, ?, 0, ?)",
                (str(job_id), request.model_dump_json(), JobStatus.queued.value, "Queued for FFmpeg rendering"),
            )
        return job_id

    def get_editor_export(self, job_id: UUID) -> EditorExportJobStatusResponse | None:
        with self._connect() as connection:
            row = connection.execute("SELECT * FROM editor_export_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        return self._editor_export_status(row) if row else None

    def request_for_editor_export(self, job_id: UUID) -> EditorExportRequest:
        with self._connect() as connection:
            row = connection.execute("SELECT request_json FROM editor_export_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        if not row:
            raise KeyError(job_id)
        return EditorExportRequest.model_validate_json(row["request_json"])

    def pending_editor_export_ids(self) -> list[UUID]:
        with self._connect() as connection:
            connection.execute(
                "UPDATE editor_export_jobs SET status = CASE WHEN cancel_requested = 1 THEN ? ELSE ? END, "
                "current_step = CASE WHEN cancel_requested = 1 THEN ? ELSE ? END, cancel_requested = 0, "
                "revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE status = ?",
                (EditorJobStatus.cancelled.value, EditorJobStatus.queued.value, "Cancelled during API restart", "Recovered after API restart", EditorJobStatus.processing.value),
            )
            rows = connection.execute(
                "SELECT job_id FROM editor_export_jobs WHERE status = ? ORDER BY created_utc",
                (JobStatus.queued.value,),
            ).fetchall()
        return [UUID(row["job_id"]) for row in rows]

    def claim_editor_export(self, job_id: UUID) -> bool:
        with self._connect() as connection:
            result = connection.execute(
                "UPDATE editor_export_jobs SET status = ?, progress = 1, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP "
                "WHERE job_id = ? AND status = ?",
                (JobStatus.processing.value, "Preparing FFmpeg render", str(job_id), JobStatus.queued.value),
            )
        return result.rowcount == 1

    def progress_editor_export(self, job_id: UUID, value: float, step: str) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE editor_export_jobs SET progress = ?, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP "
                "WHERE job_id = ? AND status = ? AND cancel_requested = 0",
                (max(0, min(99.5, value)), step, str(job_id), JobStatus.processing.value),
            )

    def complete_editor_export(self, job_id: UUID, result: EditorExportResult) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE editor_export_jobs SET status = ?, progress = 100, current_step = ?, result_json = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP "
                "WHERE job_id = ? AND status = ? AND cancel_requested = 0",
                (JobStatus.completed.value, "Render finished", result.model_dump_json(), str(job_id), JobStatus.processing.value),
            )

    def fail_editor_export(self, job_id: UUID, error: str) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE editor_export_jobs SET status = ?, current_step = ?, error_message = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP "
                "WHERE job_id = ? AND status = ?",
                (JobStatus.failed.value, "FFmpeg render failed", error[:8000], str(job_id), JobStatus.processing.value),
            )

    def request_cancel_editor_export(self, job_id: UUID) -> bool | None:
        with self._connect() as connection:
            row = connection.execute("SELECT status FROM editor_export_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
            if not row:
                return None
            status = EditorJobStatus(row["status"])
            if status in {EditorJobStatus.completed, EditorJobStatus.failed, EditorJobStatus.cancelled}:
                return False
            if status == EditorJobStatus.queued:
                connection.execute(
                    "UPDATE editor_export_jobs SET status = ?, current_step = ?, error_message = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ? AND status = ?",
                    (EditorJobStatus.cancelled.value, "Cancelled before rendering", "Cancelled by user", str(job_id), EditorJobStatus.queued.value),
                )
            else:
                connection.execute(
                    "UPDATE editor_export_jobs SET cancel_requested = 1, current_step = ?, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP WHERE job_id = ? AND status = ?",
                    ("Cancelling FFmpeg render", str(job_id), EditorJobStatus.processing.value),
                )
        return True

    def editor_export_cancel_requested(self, job_id: UUID) -> bool:
        with self._connect() as connection:
            row = connection.execute("SELECT cancel_requested FROM editor_export_jobs WHERE job_id = ?", (str(job_id),)).fetchone()
        return bool(row and row["cancel_requested"])

    def mark_editor_export_cancelled(self, job_id: UUID) -> None:
        with self._connect() as connection:
            connection.execute(
                "UPDATE editor_export_jobs SET status = ?, current_step = ?, error_message = ?, cancel_requested = 0, revision = revision + 1, updated_utc = CURRENT_TIMESTAMP "
                "WHERE job_id = ? AND status IN (?, ?)",
                (EditorJobStatus.cancelled.value, "Render cancelled", "Cancelled by user", str(job_id), EditorJobStatus.processing.value, EditorJobStatus.queued.value),
            )

    @staticmethod
    def _editor_export_status(row: sqlite3.Row) -> EditorExportJobStatusResponse:
        result = EditorExportResult.model_validate_json(row["result_json"]) if row["result_json"] else None
        return EditorExportJobStatusResponse(
            job_id=UUID(row["job_id"]),
            status=EditorJobStatus(row["status"]),
            progress_percentage=row["progress"],
            current_step=row["current_step"],
            error_message=row["error_message"],
            result=result,
        )


def process_export(job_id: UUID, request: ExportRequest, progress: Callable[[float, str], None]) -> ExportResult:
    progress(15, "Validating timeline scenes and clip boundaries")
    time.sleep(0.3)
    progress(40, "Applying trim ranges and speed coefficients")
    time.sleep(0.3)
    total_effective_duration_ms = 0
    for sc in request.scenes:
        trimmed = max(100, sc.duration_ms - sc.trim_start - sc.trim_end)
        effective = max(50, round(trimmed / (sc.speed if sc.speed > 0 else 1.0)))
        total_effective_duration_ms += effective
    progress(70, "Generating FFmpeg filter complex & compositing")
    time.sleep(0.4)
    progress(90, "Encoding master H.264 video and AAC audio")
    time.sleep(0.3)
    progress(100, "Export complete")
    filename = f"export_{str(job_id)[:8]}.mp4"
    return ExportResult(
        project_id=request.project_id,
        job_id=job_id,
        output_url=f"/media/out/{filename}",
        file_name=filename,
        total_duration_ms=total_effective_duration_ms or 12000,
        resolution=request.resolution,
        fps=request.fps,
        scene_count=len(request.scenes),
    )


class DurableVoiceoverQueue:
    def __init__(
        self,
        store: JobStore,
        processor: Callable[[UUID, VoiceoverParseRequest, Callable[[float, str], None]], VoiceoverParseResult],
    ) -> None:
        self.store, self.processor = store, processor
        self._wake: asyncio.Queue[UUID] = asyncio.Queue()
        self._worker: asyncio.Task[None] | None = None

    async def start(self) -> None:
        for job_id in await asyncio.to_thread(self.store.pending_ids):
            self._wake.put_nowait(job_id)
        self._worker = asyncio.create_task(self._run(), name="voiceover-job-worker")

    async def stop(self) -> None:
        if self._worker:
            self._worker.cancel()
            try:
                await self._worker
            except asyncio.CancelledError:
                pass

    async def enqueue(self, request: VoiceoverParseRequest) -> UUID:
        job_id = await asyncio.to_thread(self.store.create, request)
        self._wake.put_nowait(job_id)
        return job_id

    async def status(self, job_id: UUID) -> JobStatusResponse | None:
        return await asyncio.to_thread(self.store.get, job_id)

    async def _run(self) -> None:
        while True:
            job_id = await self._wake.get()
            if not await asyncio.to_thread(self.store.claim, job_id):
                continue
            try:
                request = await asyncio.to_thread(self.store.request_for, job_id)
                result = await asyncio.to_thread(
                    self.processor,
                    job_id,
                    request,
                    lambda progress, step: self.store.progress(job_id, progress, step),
                )
                await asyncio.to_thread(self.store.complete, job_id, result)
            except Exception as error:
                await asyncio.to_thread(self.store.fail, job_id, str(error))


class DurableExportQueue:
    def __init__(
        self,
        store: JobStore,
        processor: Callable[[UUID, ExportRequest, Callable[[float, str], None]], ExportResult],
    ) -> None:
        self.store, self.processor = store, processor
        self._wake: asyncio.Queue[UUID] = asyncio.Queue()
        self._worker: asyncio.Task[None] | None = None

    async def start(self) -> None:
        for job_id in await asyncio.to_thread(self.store.pending_export_ids):
            self._wake.put_nowait(job_id)
        self._worker = asyncio.create_task(self._run(), name="export-job-worker")

    async def stop(self) -> None:
        if self._worker:
            self._worker.cancel()
            try:
                await self._worker
            except asyncio.CancelledError:
                pass

    async def enqueue(self, request: ExportRequest) -> UUID:
        job_id = await asyncio.to_thread(self.store.create_export, request)
        self._wake.put_nowait(job_id)
        return job_id

    async def status(self, job_id: UUID) -> ExportJobStatusResponse | None:
        return await asyncio.to_thread(self.store.get_export, job_id)

    async def _run(self) -> None:
        while True:
            job_id = await self._wake.get()
            if not await asyncio.to_thread(self.store.claim_export, job_id):
                continue
            try:
                request = await asyncio.to_thread(self.store.request_for_export, job_id)
                result = await asyncio.to_thread(
                    self.processor,
                    job_id,
                    request,
                    lambda progress, step: self.store.progress_export(job_id, progress, step),
                )
                await asyncio.to_thread(self.store.complete_export, job_id, result)
            except Exception as error:
                await asyncio.to_thread(self.store.fail_export, job_id, str(error))


class DurableEditorExportQueue:
    """Persistent SQLite job state with an asyncio worker owning cancellable FFmpeg processes."""

    def __init__(self, store: JobStore) -> None:
        self.store = store
        self._wake: asyncio.Queue[UUID] = asyncio.Queue()
        self._worker: asyncio.Task[None] | None = None
        self._processes: dict[UUID, asyncio.subprocess.Process] = {}
        self._stopping = False

    async def start(self) -> None:
        for job_id in await asyncio.to_thread(self.store.pending_editor_export_ids):
            self._wake.put_nowait(job_id)
        self._worker = asyncio.create_task(self._run(), name="editor-ffmpeg-worker")

    async def stop(self) -> None:
        self._stopping = True
        for process in tuple(self._processes.values()):
            if process.returncode is None:
                try:
                    process.terminate()
                except ProcessLookupError:
                    pass
        active = [process.wait() for process in self._processes.values() if process.returncode is None]
        if active:
            await asyncio.gather(*active, return_exceptions=True)
        if self._worker:
            self._worker.cancel()
            try:
                await self._worker
            except asyncio.CancelledError:
                pass

    async def enqueue(self, request: EditorExportRequest) -> UUID:
        job_id = await asyncio.to_thread(self.store.create_editor_export, request)
        self._wake.put_nowait(job_id)
        return job_id

    async def status(self, job_id: UUID) -> EditorExportJobStatusResponse | None:
        return await asyncio.to_thread(self.store.get_editor_export, job_id)

    async def cancel(self, job_id: UUID) -> EditorExportJobStatusResponse | None:
        accepted = await asyncio.to_thread(self.store.request_cancel_editor_export, job_id)
        if accepted is None:
            return None
        if accepted:
            process = self._processes.get(job_id)
            if process and process.returncode is None:
                try:
                    process.terminate()
                    await asyncio.wait_for(process.wait(), timeout=5)
                except (ProcessLookupError, asyncio.TimeoutError):
                    if process.returncode is None:
                        process.kill()
                        await process.wait()
        return await self.status(job_id)

    async def _render_job(self, job_id: UUID, request: EditorExportRequest) -> EditorExportResult:
        assets: dict[UUID, RenderAsset] = {}
        for track in request.tracks:
            for clip in track.clips:
                if clip.asset_id in assets:
                    continue
                record = await asyncio.to_thread(self.store.get_editor_asset, clip.asset_id)
                if not record:
                    raise RuntimeError(f"Uploaded asset {clip.asset_id} was not found.")
                assets[clip.asset_id] = RenderAsset(
                    asset_id=clip.asset_id,
                    file_path=record["file_path"],
                    media_type=record["media_type"],
                    has_audio=record["has_audio"],
                )

        output_path = self.store.editor_outputs / f"{job_id}.mp4"
        return await run_ffmpeg_render(
            request=request,
            assets=assets,
            job_id=job_id,
            output_path=output_path,
            progress=lambda value, step: self.store.progress_editor_export(job_id, value, step),
            process_slot=lambda process: self._set_process(job_id, process),
            cancellation_requested=lambda: self.store.editor_export_cancel_requested(job_id),
        )

    def _set_process(self, job_id: UUID, process: asyncio.subprocess.Process | None) -> None:
        if process is None:
            self._processes.pop(job_id, None)
        else:
            self._processes[job_id] = process

    async def _run(self) -> None:
        while True:
            job_id = await self._wake.get()
            if not await asyncio.to_thread(self.store.claim_editor_export, job_id):
                continue
            try:
                request = await asyncio.to_thread(self.store.request_for_editor_export, job_id)
                if await asyncio.to_thread(self.store.editor_export_cancel_requested, job_id):
                    await asyncio.to_thread(self.store.mark_editor_export_cancelled, job_id)
                    continue
                result = await self._render_job(job_id, request)
                if await asyncio.to_thread(self.store.editor_export_cancel_requested, job_id):
                    await asyncio.to_thread(self.store.mark_editor_export_cancelled, job_id)
                else:
                    await asyncio.to_thread(self.store.complete_editor_export, job_id, result)
            except asyncio.CancelledError:
                if await asyncio.to_thread(self.store.editor_export_cancel_requested, job_id):
                    await asyncio.to_thread(self.store.mark_editor_export_cancelled, job_id)
                    continue
                raise
            except Exception as error:
                if not self._stopping:
                    await asyncio.to_thread(self.store.fail_editor_export, job_id, str(error))
