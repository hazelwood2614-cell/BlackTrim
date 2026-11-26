"""FFmpeg helpers for the browser timeline editor's server-side export jobs."""

from __future__ import annotations

import asyncio
import os
import re
import shutil
import subprocess
from dataclasses import dataclass
from pathlib import Path
from typing import Callable
from uuid import UUID

from .domain import (
    EditorExportRequest,
    EditorExportResult,
    EditorMediaType,
    EditorTimelineClip,
)


@dataclass(frozen=True)
class RenderAsset:
    asset_id: UUID
    file_path: Path
    media_type: EditorMediaType
    has_audio: bool


ProgressCallback = Callable[[float, str], None]


def resolve_ffmpeg() -> str:
    executable = shutil.which("ffmpeg")
    if executable:
        return executable
    try:
        import imageio_ffmpeg

        bundled = imageio_ffmpeg.get_ffmpeg_exe()
        if Path(bundled).is_file():
            return bundled
    except Exception:
        pass
    raise RuntimeError(
        "FFmpeg is unavailable. Install ffmpeg or ensure the imageio-ffmpeg dependency is installed."
    )


def _probe_audio(ffmpeg: str, file_path: Path) -> bool:
    ffprobe = shutil.which("ffprobe")
    if ffprobe:
        try:
            result = subprocess.run(
                [
                    ffprobe, "-v", "error", "-select_streams", "a:0",
                    "-show_entries", "stream=index", "-of", "csv=p=0", str(file_path),
                ],
                capture_output=True,
                text=True,
                timeout=15,
                check=False,
            )
            return result.returncode == 0 and bool(result.stdout.strip())
        except (OSError, subprocess.TimeoutExpired):
            pass

    try:
        result = subprocess.run(
            [
                ffmpeg, "-hide_banner", "-nostdin", "-v", "error", "-i", str(file_path),
                "-map", "0:a:0", "-frames:a", "1", "-f", "null", "-",
            ],
            capture_output=True,
            text=True,
            timeout=15,
            check=False,
        )
        return result.returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


def probe_asset_audio(file_path: Path, media_type: EditorMediaType) -> bool:
    if media_type == EditorMediaType.audio:
        return True
    if media_type != EditorMediaType.video:
        return False
    try:
        return _probe_audio(resolve_ffmpeg(), file_path)
    except RuntimeError:
        return False


def _number(value: float) -> str:
    return f"{value:.9f}".rstrip("0").rstrip(".") or "0"


def _atempo_chain(speed: float) -> str:
    factors: list[float] = []
    remainder = speed
    while remainder > 2.0:
        factors.append(2.0)
        remainder /= 2.0
    while remainder < 0.5:
        factors.append(0.5)
        remainder /= 0.5
    factors.append(remainder)
    return ",".join(f"atempo={_number(factor)}" for factor in factors)


def _source_bounds(clip: EditorTimelineClip, timeline_fps: int) -> tuple[float, float]:
    source_in_frame = clip.source_start_frame + clip.trim_in_frames
    source_frames = clip.source_duration_frames - clip.trim_in_frames - clip.trim_out_frames
    return source_in_frame / timeline_fps, source_frames / timeline_fps


def _track_is_enabled(track: object, tracks: list[object]) -> bool:
    """Apply mute and same-type solo rules; `enabled` may further disable legacy callers."""
    lane = getattr(track, "lane")
    if getattr(track, "muted", False) or getattr(track, "enabled", None) is False:
        return False
    solo_tracks = [
        candidate for candidate in tracks
        if getattr(candidate, "lane") == lane
        and getattr(candidate, "solo", False)
        and not getattr(candidate, "muted", False)
        and getattr(candidate, "enabled", None) is not False
    ]
    return not solo_tracks or bool(getattr(track, "solo", False))


def build_ffmpeg_command(
    request: EditorExportRequest,
    assets: dict[UUID, RenderAsset],
    output_path: Path,
    ffmpeg: str | None = None,
) -> tuple[list[str], float, int]:
    executable = ffmpeg or resolve_ffmpeg()
    width, height = request.settings.dimensions
    timeline_fps = request.timeline_fps
    output_fps = request.settings.fps
    all_clips = [clip for track in request.tracks for clip in track.clips]
    total_frames = max(clip.start_frame + clip.duration_frames for clip in all_clips)
    duration = total_frames / timeline_fps
    effective_tracks = [track for track in request.tracks if _track_is_enabled(track, request.tracks)]
    effective_tracks.sort(key=lambda track: (0 if track.lane == "visual" else 1, track.order, track.track_id))
    if not any(track.lane == "visual" and track.clips for track in effective_tracks):
        raise ValueError(
            "Cannot render an export without a visible video clip. Unmute a video track or clear video solo, then retry."
        )
    active_clips = [clip for track in effective_tracks for clip in track.clips]
    input_assets: list[RenderAsset] = []
    clip_inputs: dict[str, int] = {}

    for track in effective_tracks:
        for clip in track.clips:
            asset = assets.get(clip.asset_id)
            if asset is None or not asset.file_path.is_file():
                raise RuntimeError(f"Uploaded asset {clip.asset_id} is missing from the render workspace.")
            if track.lane == "audio" and asset.media_type != EditorMediaType.audio:
                raise RuntimeError(f"Clip {clip.clip_id} is not an audio asset but is assigned to an audio track.")
            if track.lane == "visual" and asset.media_type == EditorMediaType.audio:
                raise RuntimeError(f"Clip {clip.clip_id} is an audio asset but is assigned to a visual track.")
            input_index = len(input_assets)
            input_assets.append(asset)
            clip_inputs[clip.clip_id] = input_index

    graph: list[str] = [
        f"color=c=black:s={width}x{height}:r={output_fps}:d={_number(duration)},format=yuv420p[base0]"
    ]
    base_label = "base0"
    video_index = 0
    audio_labels: list[str] = []
    audio_solo_active = any(
        track.lane == "audio" and track.solo and not track.muted and track.enabled is not False
        for track in request.tracks
    )

    for track in effective_tracks:
        for clip in track.clips:
            asset = assets[clip.asset_id]
            input_index = clip_inputs[clip.clip_id]
            start = clip.start_frame / timeline_fps
            clip_duration = clip.duration_frames / timeline_fps
            source_start, source_duration = _source_bounds(clip, timeline_fps)
            if track.lane == "visual":
                video_label = f"v{video_index}"
                output_frames = max(1, round(clip.duration_frames * output_fps / timeline_fps))
                if asset.media_type == EditorMediaType.image:
                    trim = f"trim=duration={_number(source_duration)}"
                else:
                    trim = f"trim=start={_number(source_start)}:duration={_number(source_duration)}"
                graph.append(
                    f"[{input_index}:v:0]{trim},setpts=(PTS-STARTPTS)/{_number(clip.speed)},"
                    f"fps={output_fps},scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2,"
                    f"format=rgba,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:color=black@0.0,setsar=1,"
                    f"tpad=stop_mode=clone:stop_duration={_number(clip_duration)},"
                    f"trim=end_frame={output_frames},setpts=PTS-STARTPTS+{_number(start)}/TB[{video_label}]"
                )
                next_base = f"base{video_index + 1}"
                end = start + clip_duration
                graph.append(
                    f"[{base_label}][{video_label}]overlay=x=0:y=0:eof_action=pass:shortest=0:"
                    f"enable='between(t,{_number(start)},{_number(end)})'[{next_base}]"
                )
                base_label = next_base
                video_index += 1

            includes_audio = track.lane == "audio" or (asset.has_audio and not audio_solo_active)
            if includes_audio:
                audio_label = f"a{len(audio_labels)}"
                fade_in = min(clip.fade_in_frames, clip.duration_frames) / timeline_fps
                fade_out = min(clip.fade_out_frames, clip.duration_frames) / timeline_fps
                filters = [
                    f"atrim=start={_number(source_start)}:duration={_number(source_duration)}",
                    "asetpts=PTS-STARTPTS",
                    _atempo_chain(clip.speed),
                    "aresample=48000",
                    "aformat=sample_fmts=fltp:channel_layouts=stereo",
                    f"volume={_number(clip.gain)}",
                ]
                if clip.pan:
                    filters.append(f"stereotools=balance_out={_number(clip.pan)}")
                if fade_in:
                    filters.append(f"afade=t=in:st=0:d={_number(fade_in)}")
                if fade_out:
                    filters.append(
                        f"afade=t=out:st={_number(max(0.0, clip_duration - fade_out))}:d={_number(fade_out)}"
                    )
                filters.extend(
                    [
                        f"apad=pad_dur={_number(clip_duration)}",
                        f"atrim=duration={_number(clip_duration)}",
                        f"asetpts=PTS-STARTPTS+{_number(start)}/TB",
                    ]
                )
                graph.append(f"[{input_index}:a:0]{','.join(filters)}[{audio_label}]")
                audio_labels.append(audio_label)

    graph.append(
        f"anullsrc=r=48000:cl=stereo,atrim=duration={_number(duration)},asetpts=PTS-STARTPTS[asilence]"
    )
    audio_inputs = "".join(f"[{label}]" for label in [*audio_labels, "asilence"])
    graph.append(
        f"{audio_inputs}amix=inputs={len(audio_labels) + 1}:duration=longest:normalize=0:"
        f"dropout_transition=0,alimiter=limit=0.95,atrim=duration={_number(duration)},asetpts=PTS-STARTPTS[aout]"
    )
    graph.append(f"[{base_label}]trim=duration={_number(duration)},setpts=PTS-STARTPTS[vout]")

    command = [executable, "-hide_banner", "-nostdin", "-y"]
    for asset in input_assets:
        if asset.media_type == EditorMediaType.image:
            command.extend(["-loop", "1", "-framerate", str(timeline_fps), "-i", str(asset.file_path)])
        else:
            command.extend(["-i", str(asset.file_path)])
    command.extend(
        [
            "-filter_complex", ";".join(graph),
            "-map", "[vout]", "-map", "[aout]",
            "-c:v", request.settings.video_codec,
            "-preset", "veryfast",
            "-crf", str(request.settings.crf),
            "-pix_fmt", "yuv420p",
            "-r", str(output_fps),
            "-c:a", request.settings.audio_codec,
            "-b:a", "192k",
            "-movflags", "+faststart",
            "-progress", "pipe:1",
            "-stats_period", "0.25",
            "-nostats",
            str(output_path),
        ]
    )
    return command, duration, len(active_clips)


async def run_ffmpeg_render(
    request: EditorExportRequest,
    assets: dict[UUID, RenderAsset],
    job_id: UUID,
    output_path: Path,
    progress: ProgressCallback,
    process_slot: Callable[[asyncio.subprocess.Process | None], None],
    cancellation_requested: Callable[[], bool],
) -> EditorExportResult:
    ffmpeg = resolve_ffmpeg()
    command, expected_duration, clip_count = build_ffmpeg_command(request, assets, output_path, ffmpeg)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    partial_path = output_path.with_name(f"{output_path.stem}.partial{output_path.suffix}")
    command[-1] = str(partial_path)
    progress(2, "Starting FFmpeg renderer")
    if cancellation_requested():
        raise asyncio.CancelledError

    try:
        process = await asyncio.create_subprocess_exec(
            *command,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
        )
    except OSError as error:
        raise RuntimeError(f"Could not start FFmpeg: {error}") from error
    process_slot(process)
    stderr_tail = bytearray()

    async def read_progress() -> None:
        assert process.stdout is not None
        async for line in process.stdout:
            text = line.decode("utf-8", errors="replace").strip()
            if text.startswith("out_time_us="):
                try:
                    current_seconds = int(text.partition("=")[2]) / 1_000_000
                except ValueError:
                    continue
                percent = min(99.5, max(2.0, 2.0 + (current_seconds / max(expected_duration, 0.001)) * 97.0))
                progress(percent, "Encoding H.264 video and AAC audio")

    async def read_errors() -> None:
        assert process.stderr is not None
        async for chunk in process.stderr:
            stderr_tail.extend(chunk)
            if len(stderr_tail) > 32_000:
                del stderr_tail[:-32_000]

    try:
        await asyncio.gather(read_progress(), read_errors(), process.wait())
    finally:
        process_slot(None)

    if cancellation_requested():
        partial_path.unlink(missing_ok=True)
        raise asyncio.CancelledError
    if process.returncode != 0:
        partial_path.unlink(missing_ok=True)
        details = stderr_tail.decode("utf-8", errors="replace").strip()
        details = re.sub(r"\x1b\[[0-9;]*m", "", details)
        raise RuntimeError(
            f"FFmpeg exited with code {process.returncode}. "
            f"{details[-6000:] or 'No FFmpeg diagnostic text was produced.'}"
        )
    if not partial_path.is_file() or partial_path.stat().st_size <= 0:
        partial_path.unlink(missing_ok=True)
        raise RuntimeError("FFmpeg reported success but did not produce a video file.")

    os.replace(partial_path, output_path)
    width, height = request.settings.dimensions
    file_name = f"blacktrim_{str(job_id)[:8]}.mp4"
    return EditorExportResult(
        project_id=request.project_id,
        job_id=job_id,
        file_name=file_name,
        output_url=f"/api/v1/jobs/{job_id}/download",
        total_duration_ms=round(expected_duration * 1000),
        resolution=f"{width}x{height}",
        fps=request.settings.fps,
        clip_count=clip_count,
    )
