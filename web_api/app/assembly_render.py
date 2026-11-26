"""FFmpeg renderer for the narration scene-card assembly workflow."""

from __future__ import annotations

import os
import shutil
import subprocess
import textwrap
from pathlib import Path
from typing import Callable
from urllib.parse import unquote, urlparse
from uuid import UUID

from .domain import ExportRequest, ExportResult
from .editor_render import resolve_ffmpeg

ProgressCallback = Callable[[float, str], None]

_PALETTE = ("0x172638", "0x21354a", "0x183b3e", "0x3b2b36", "0x29334a", "0x203c36")


def _number(value: float) -> str:
    return f"{value:.9f}".rstrip("0").rstrip(".") or "0"


def _atempo(speed: float) -> str:
    factors: list[float] = []
    remaining = speed
    while remaining > 2.0:
        factors.append(2.0)
        remaining /= 2.0
    while remaining < 0.5:
        factors.append(0.5)
        remaining /= 0.5
    factors.append(remaining)
    return ",".join(f"atempo={_number(factor)}" for factor in factors)


def _scene_text(scene: object, width: int) -> str:
    columns = max(28, min(68, width // 24))
    title = f"SCENE {int(getattr(scene, 'index', 0)) + 1:02d}"
    narration = textwrap.fill(" ".join(str(getattr(scene, "text", "Narration scene")).split()), columns)
    prompt = " ".join(str(getattr(scene, "suggested_visual_prompt", "")).split())
    parts = [title, "", narration or "Narration scene"]
    if prompt:
        parts.extend(["", "VISUAL DIRECTION", textwrap.fill(prompt, columns)])
    return "\n".join(parts)


def _filter_path(path: Path) -> str:
    value = path.resolve().as_posix()
    return value.replace("\\", "\\\\").replace(":", "\\:").replace("'", "\\'")


def _font_file() -> Path | None:
    configured = os.environ.get("BLACKTRIM_FONT_PATH")
    candidates = [Path(configured)] if configured else []
    candidates.extend(
        [
            Path("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"),
            Path("/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf"),
            Path("/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"),
            Path("C:/Windows/Fonts/arial.ttf"),
            Path("C:/Windows/Fonts/segoeui.ttf"),
            Path("/System/Library/Fonts/Supplemental/Arial.ttf"),
        ]
    )
    return next((path for path in candidates if path.is_file()), None)


def _audio_path(audio_file_url: str | None, upload_root: Path) -> Path | None:
    if not audio_file_url:
        return None
    parsed = urlparse(audio_file_url)
    if parsed.scheme != "file":
        raise ValueError("Narration audio must be uploaded with the export request.")
    raw_path = unquote(parsed.path)
    if os.name == "nt" and len(raw_path) > 2 and raw_path[0] == "/" and raw_path[2] == ":":
        raw_path = raw_path[1:]
    path = Path(raw_path).resolve()
    try:
        path.relative_to(upload_root.resolve())
    except ValueError as error:
        raise ValueError("Narration audio is outside the server upload workspace.") from error
    if not path.is_file():
        raise ValueError("The uploaded narration file is no longer available. Upload it again and retry.")
    return path


def build_assembly_command(
    request: ExportRequest,
    job_id: UUID,
    output_path: Path,
    upload_root: Path,
    ffmpeg: str | None = None,
) -> tuple[list[str], float, int]:
    executable = ffmpeg or resolve_ffmpeg()
    width, height = (int(part) for part in request.resolution.split("x", 1))
    ordered_scenes = sorted(request.scenes, key=lambda scene: scene.index)
    fps = request.fps
    frames_per_scene: list[int] = []
    scene_seconds: list[float] = []
    text_root = output_path.parent / "scene-cards" / str(job_id)
    text_root.mkdir(parents=True, exist_ok=True)
    font = _font_file()
    graph: list[str] = []

    for position, scene in enumerate(ordered_scenes):
        trimmed_ms = scene.duration_ms - scene.trim_start - scene.trim_end
        frames = max(1, round((trimmed_ms / 1000 / scene.speed) * fps))
        duration = frames / fps
        frames_per_scene.append(frames)
        scene_seconds.append(duration)
        text_path = text_root / f"scene-{position + 1:03}.txt"
        text_path.write_text(_scene_text(scene, width), encoding="utf-8")
        font_filter = f":fontfile='{_filter_path(font)}'" if font else ""
        font_size = max(28, round(height * 0.064))
        card = _PALETTE[position % len(_PALETTE)]
        graph.append(
            f"color=c={card}:s={width}x{height}:r={fps}:d={_number(duration)},"
            f"drawtext=textfile='{_filter_path(text_path)}'{font_filter}:"
            f"expansion=none:fontcolor=white:fontsize={font_size}:line_spacing={max(8, font_size // 4)}:"
            f"x=(w-text_w)/2:y=(h-text_h)/2:box=1:boxcolor=black@0.42:boxborderw={font_size // 2},"
            f"format=yuv420p,trim=end_frame={frames},setpts=PTS-STARTPTS[v{position}]"
        )

    video_inputs = "".join(f"[v{index}]" for index in range(len(ordered_scenes)))
    graph.append(f"{video_inputs}concat=n={len(ordered_scenes)}:v=1:a=0[vout]")
    total_duration = sum(scene_seconds)
    audio_path = _audio_path(request.audio_file_url, upload_root)
    if audio_path:
        audio_labels: list[str] = []
        for index, (scene, duration) in enumerate(zip(ordered_scenes, scene_seconds)):
            source_start = (scene.start_time_ms + scene.trim_start) / 1000
            source_duration = (scene.duration_ms - scene.trim_start - scene.trim_end) / 1000
            label = f"a{index}"
            graph.append(
                f"[0:a:0]atrim=start={_number(source_start)}:duration={_number(source_duration)},"
                f"asetpts=PTS-STARTPTS,{_atempo(scene.speed)},aresample=48000,"
                f"aformat=sample_fmts=fltp:channel_layouts=stereo,apad=pad_dur={_number(duration)},"
                f"atrim=duration={_number(duration)},asetpts=PTS-STARTPTS[{label}]"
            )
            audio_labels.append(label)
        audio_inputs = "".join(f"[{label}]" for label in audio_labels)
        graph.append(f"{audio_inputs}concat=n={len(audio_labels)}:v=0:a=1[aout]")
    else:
        graph.append(
            f"anullsrc=r=48000:cl=stereo,atrim=duration={_number(total_duration)},"
            "asetpts=PTS-STARTPTS[aout]"
        )

    command = [executable, "-hide_banner", "-nostdin", "-y", "-loglevel", "error"]
    if audio_path:
        command.extend(["-i", str(audio_path)])
    command.extend(
        [
            "-filter_complex", ";".join(graph),
            "-map", "[vout]", "-map", "[aout]",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
            "-pix_fmt", "yuv420p", "-r", str(fps),
            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart",
            "-progress", "pipe:1", "-stats_period", "0.25", "-nostats",
            str(output_path),
        ]
    )
    return command, total_duration, sum(frames_per_scene)


def render_assembly_export(
    job_id: UUID,
    request: ExportRequest,
    output_root: Path,
    upload_root: Path,
    progress: ProgressCallback,
) -> ExportResult:
    ffmpeg = resolve_ffmpeg()
    output_root.mkdir(parents=True, exist_ok=True)
    output_path = output_root / f"{job_id}.mp4"
    partial_path = output_root / f"{job_id}.partial.mp4"
    command, expected_duration, _ = build_assembly_command(request, job_id, partial_path, upload_root, ffmpeg)
    progress(2, "Preparing storyboard scenes and narration")
    try:
        process = subprocess.Popen(
            command,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
            errors="replace",
            bufsize=1,
        )
    except OSError as error:
        raise RuntimeError(f"Could not start FFmpeg: {error}") from error

    log_tail: list[str] = []
    assert process.stdout is not None
    for line in process.stdout:
        value = line.strip()
        if not value:
            continue
        log_tail.append(value)
        if len(log_tail) > 80:
            del log_tail[:-80]
        if value.startswith("out_time_us="):
            try:
                seconds = int(value.partition("=")[2]) / 1_000_000
            except ValueError:
                continue
            percentage = min(99.5, max(2.0, 2.0 + seconds / max(expected_duration, 0.001) * 97.0))
            progress(percentage, "Rendering scene cards and encoding MP4")

    return_code = process.wait()
    if return_code != 0:
        details = "\n".join(log_tail).strip()
        raise RuntimeError(f"FFmpeg could not render this export (exit {return_code}). {details}".strip())
    if not partial_path.is_file() or partial_path.stat().st_size == 0:
        raise RuntimeError("FFmpeg completed without producing a video file.")
    partial_path.replace(output_path)
    file_name = f"BlackTrim-assembly-{str(job_id)[:8]}.mp4"
    total_duration_ms = round(expected_duration * 1000)
    progress(99.5, "Validating rendered MP4")
    return ExportResult(
        project_id=request.project_id,
        job_id=job_id,
        output_url=f"/api/v1/jobs/export/{job_id}/download",
        file_name=file_name,
        total_duration_ms=total_duration_ms,
        resolution=request.resolution,
        fps=request.fps,
        scene_count=len(request.scenes),
    )
