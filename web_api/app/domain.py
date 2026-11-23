"""Versioned, provider-neutral API contracts for the voiceover assembly and export services."""

from __future__ import annotations

from enum import StrEnum
from typing import Annotated
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator


class VoiceoverParseOptions(BaseModel):
    model_config = ConfigDict(extra="forbid")
    silence_threshold_db: Annotated[float, Field(default=-40, ge=-96, le=0)] = -40
    min_silence_duration_ms: Annotated[int, Field(default=300, ge=1, le=60_000)] = 300
    extract_keywords: bool = True


class VoiceoverParseRequest(BaseModel):
    """JSON request. Multipart callers provide the same fields in `metadata` plus `audio_file`."""

    model_config = ConfigDict(extra="forbid")
    project_id: UUID
    script_text: Annotated[str, Field(min_length=1, max_length=250_000)]
    audio_file_url: str | None = None
    options: VoiceoverParseOptions = Field(default_factory=VoiceoverParseOptions)

    @field_validator("audio_file_url")
    @classmethod
    def supported_audio_source(cls, value: str | None) -> str | None:
        if value is None:
            return value
        if not value.startswith(("https://", "http://", "file://")):
            raise ValueError("audio_file_url must use https://, http://, or file://")
        if not value.lower().split("?", 1)[0].endswith((".mp3", ".wav")):
            raise ValueError("audio_file_url must reference an MP3 or WAV file")
        return value


class ScriptSceneMarker(BaseModel):
    model_config = ConfigDict(extra="ignore")
    scene_id: UUID
    index: Annotated[int, Field(ge=0)]
    text: Annotated[str, Field(min_length=1)]
    start_time_ms: Annotated[int, Field(ge=0)]
    end_time_ms: Annotated[int, Field(gt=0)]
    duration_ms: Annotated[int, Field(gt=0)]
    extracted_keywords: list[Annotated[str, Field(min_length=1, max_length=100)]] = Field(default_factory=list)
    suggested_visual_prompt: str = ""
    trim_start: int = 0
    trim_end: int = 0
    speed: float = 1.0

    @model_validator(mode="after")
    def duration_matches_range(self) -> "ScriptSceneMarker":
        if self.end_time_ms <= self.start_time_ms:
            raise ValueError("end_time_ms must be greater than start_time_ms")
        if self.duration_ms != self.end_time_ms - self.start_time_ms:
            raise ValueError("duration_ms must equal end_time_ms - start_time_ms")
        return self


class AudioMetadata(BaseModel):
    model_config = ConfigDict(extra="forbid")
    sample_rate: Annotated[int, Field(gt=0)]
    channels: Annotated[int, Field(gt=0, le=32)]
    format: Annotated[str, Field(pattern=r"^(mp3|wav)$")]


class VoiceoverParseResult(BaseModel):
    model_config = ConfigDict(extra="ignore")
    project_id: UUID
    job_id: UUID
    total_duration_ms: Annotated[int, Field(gt=0)]
    scenes: list[ScriptSceneMarker]
    audio_metadata: AudioMetadata


class JobStatus(StrEnum):
    queued = "queued"
    processing = "processing"
    completed = "completed"
    failed = "failed"


class JobStatusResponse(BaseModel):
    model_config = ConfigDict(extra="ignore")
    job_id: UUID
    status: JobStatus
    progress_percentage: Annotated[float, Field(ge=0, le=100)]
    current_step: str
    error_message: str | None = None
    result: VoiceoverParseResult | None = None

    @model_validator(mode="after")
    def completed_jobs_have_a_result(self) -> "JobStatusResponse":
        if self.status == JobStatus.completed and self.result is None:
            raise ValueError("completed jobs require a result")
        if self.status != JobStatus.completed and self.result is not None:
            raise ValueError("only completed jobs may expose a result")
        return self


class JobAcceptedResponse(BaseModel):
    model_config = ConfigDict(extra="ignore")
    job_id: UUID
    status: JobStatus = JobStatus.queued
    status_url: str


class ExportScene(BaseModel):
    model_config = ConfigDict(extra="ignore")
    scene_id: UUID | str
    index: int = 0
    text: str = ""
    start_time_ms: int = 0
    end_time_ms: int = 0
    duration_ms: int = 0
    trim_start: int = 0
    trim_end: int = 0
    speed: float = 1.0
    extracted_keywords: list[str] = Field(default_factory=list)
    suggested_visual_prompt: str = ""


class ExportRequest(BaseModel):
    model_config = ConfigDict(extra="ignore")
    project_id: UUID
    scenes: list[ExportScene]
    resolution: str = "1920x1080"
    fps: int = 30


class ExportResult(BaseModel):
    model_config = ConfigDict(extra="ignore")
    project_id: UUID
    job_id: UUID
    output_url: str
    file_name: str
    total_duration_ms: int
    resolution: str
    fps: int
    scene_count: int


class ExportJobStatusResponse(BaseModel):
    model_config = ConfigDict(extra="ignore")
    job_id: UUID
    status: JobStatus
    progress_percentage: float
    current_step: str
    error_message: str | None = None
    result: ExportResult | None = None
