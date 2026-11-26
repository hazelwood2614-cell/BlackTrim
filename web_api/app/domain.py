"""Versioned, provider-neutral API contracts for the voiceover assembly and export services."""

from __future__ import annotations

from enum import StrEnum
from typing import Annotated, Literal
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
        if not value.startswith("file://"):
            raise ValueError("Remote audio URLs are not supported. Upload an MP3 or WAV file with multipart form data.")
        if not value.lower().split("?", 1)[0].endswith((".mp3", ".wav")):
            raise ValueError("audio_file_url must reference an uploaded MP3 or WAV file")
        return value


class ScriptSceneMarker(BaseModel):
    model_config = ConfigDict(extra="forbid")
    scene_id: UUID
    index: Annotated[int, Field(ge=0)]
    text: Annotated[str, Field(min_length=1)]
    start_time_ms: Annotated[int, Field(ge=0)]
    end_time_ms: Annotated[int, Field(gt=0)]
    duration_ms: Annotated[int, Field(gt=0)]
    extracted_keywords: list[Annotated[str, Field(min_length=1, max_length=100)]] = Field(default_factory=list)
    suggested_visual_prompt: str = ""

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
    model_config = ConfigDict(extra="forbid")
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


class EditorJobStatus(StrEnum):
    queued = "queued"
    processing = "processing"
    completed = "completed"
    failed = "failed"
    cancelled = "cancelled"


class JobStatusResponse(BaseModel):
    model_config = ConfigDict(extra="forbid")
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
    model_config = ConfigDict(extra="forbid")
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
    duration_ms: Annotated[int, Field(gt=0)] = 0
    trim_start: Annotated[int, Field(default=0, ge=0)] = 0
    trim_end: Annotated[int, Field(default=0, ge=0)] = 0
    speed: Annotated[float, Field(ge=0.5, le=4.0)] = 1.0
    extracted_keywords: list[str] = Field(default_factory=list)
    suggested_visual_prompt: str = ""

    @model_validator(mode="after")
    def trim_leaves_visible_scene(self) -> "ExportScene":
        if self.trim_start + self.trim_end >= self.duration_ms:
            raise ValueError("trim offsets must leave at least one millisecond in the scene")
        return self


class ExportRequest(BaseModel):
    model_config = ConfigDict(extra="ignore")
    project_id: UUID
    scenes: Annotated[list[ExportScene], Field(min_length=1, max_length=500)]
    resolution: Literal["1280x720", "1920x1080", "3840x2160"] = "1920x1080"
    fps: Literal[24, 25, 30, 50, 60] = 30
    audio_file_url: str | None = None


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


class EditorMediaType(StrEnum):
    video = "video"
    image = "image"
    audio = "audio"


class EditorAssetResponse(BaseModel):
    asset_id: UUID
    file_name: str
    media_type: EditorMediaType
    size_bytes: Annotated[int, Field(gt=0)]


class EditorOutputSettings(BaseModel):
    model_config = ConfigDict(extra="forbid")
    resolution: Literal["1280x720", "1920x1080", "3840x2160"] = "1920x1080"
    fps: Annotated[int, Field(ge=24, le=60)] = 30
    format: Literal["mp4"] = "mp4"
    video_codec: Literal["libx264"] = "libx264"
    audio_codec: Literal["aac"] = "aac"
    crf: Annotated[int, Field(ge=18, le=30)] = 23

    @property
    def dimensions(self) -> tuple[int, int]:
        width, height = self.resolution.split("x", 1)
        return int(width), int(height)


class EditorTimelineClip(BaseModel):
    model_config = ConfigDict(extra="forbid")
    clip_id: str = Field(min_length=1, max_length=100)
    asset_id: UUID
    start_frame: Annotated[int, Field(ge=0)]
    duration_frames: Annotated[int, Field(ge=1, le=10_800_000)]
    source_start_frame: Annotated[int, Field(default=0, ge=0)] = 0
    source_duration_frames: Annotated[int, Field(ge=1, le=10_800_000)]
    trim_in_frames: Annotated[int, Field(default=0, ge=0)] = 0
    trim_out_frames: Annotated[int, Field(default=0, ge=0)] = 0
    speed: Annotated[float, Field(ge=0.5, le=2.0)] = 1.0
    gain: Annotated[float, Field(ge=0.0, le=4.0)] = 1.0
    pan: Annotated[float, Field(ge=-1.0, le=1.0)] = 0.0
    fade_in_frames: Annotated[int, Field(default=0, ge=0)] = 0
    fade_out_frames: Annotated[int, Field(default=0, ge=0)] = 0

    @model_validator(mode="after")
    def fades_fit_clip(self) -> "EditorTimelineClip":
        if self.trim_in_frames + self.trim_out_frames >= self.source_duration_frames:
            raise ValueError("trim boundaries must leave at least one source frame")
        if self.fade_in_frames > self.duration_frames or self.fade_out_frames > self.duration_frames:
            raise ValueError("fade durations cannot exceed the timeline clip duration")
        return self


class EditorExportTrack(BaseModel):
    model_config = ConfigDict(extra="forbid")
    track_id: str = Field(min_length=1, max_length=100)
    lane: Literal["visual", "audio"]
    track_type: Literal["visual", "audio"] | None = None
    order: Annotated[int, Field(ge=0, le=31)] = 0
    muted: bool = False
    solo: bool = False
    enabled: bool | None = None
    clips: list[EditorTimelineClip] = Field(default_factory=list, max_length=500)

    @model_validator(mode="after")
    def track_type_matches_lane(self) -> "EditorExportTrack":
        if self.track_type is not None and self.track_type != self.lane:
            raise ValueError("track_type must match lane")
        return self

    @model_validator(mode="after")
    def clips_do_not_overlap(self) -> "EditorExportTrack":
        ordered = sorted(self.clips, key=lambda clip: clip.start_frame)
        for previous, current in zip(ordered, ordered[1:]):
            if current.start_frame < previous.start_frame + previous.duration_frames:
                raise ValueError(f"clips overlap on track {self.track_id}")
        return self


class EditorExportRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")
    project_id: UUID
    timeline_fps: Annotated[int, Field(ge=1, le=120)] = 30
    settings: EditorOutputSettings = Field(default_factory=EditorOutputSettings)
    tracks: list[EditorExportTrack] = Field(min_length=1, max_length=32)

    @model_validator(mode="after")
    def has_clips_and_unique_track_ids(self) -> "EditorExportRequest":
        if not any(track.clips for track in self.tracks):
            raise ValueError("at least one clip is required to export")
        enabled_tracks = [track for track in self.tracks if not track.muted and track.enabled is not False]
        visual_solo_active = any(track.lane == "visual" and track.solo for track in enabled_tracks)
        has_visible_video = any(
            track.lane == "visual"
            and (not visual_solo_active or track.solo)
            and track.clips
            for track in enabled_tracks
        )
        if not has_visible_video:
            raise ValueError(
                "at least one video clip must be on an enabled visual track; unmute a video track or clear video solo"
            )
        ids = [track.track_id for track in self.tracks]
        if len(ids) != len(set(ids)):
            raise ValueError("track_id values must be unique")
        clip_ids = [clip.clip_id for track in self.tracks for clip in track.clips]
        if len(clip_ids) != len(set(clip_ids)):
            raise ValueError("clip_id values must be unique across the timeline")
        return self


class EditorExportResult(BaseModel):
    project_id: UUID
    job_id: UUID
    file_name: str
    output_url: str
    total_duration_ms: Annotated[int, Field(gt=0)]
    resolution: str
    fps: int
    clip_count: int


class EditorExportJobStatusResponse(BaseModel):
    model_config = ConfigDict(extra="ignore")
    job_id: UUID
    status: EditorJobStatus
    progress_percentage: Annotated[float, Field(ge=0, le=100)]
    current_step: str
    error_message: str | None = None
    result: EditorExportResult | None = None

    @model_validator(mode="after")
    def status_matches_result(self) -> "EditorExportJobStatusResponse":
        if self.status == EditorJobStatus.completed and self.result is None:
            raise ValueError("completed editor jobs require a result")
        if self.status != EditorJobStatus.completed and self.result is not None:
            raise ValueError("only completed editor jobs may expose a result")
        return self
