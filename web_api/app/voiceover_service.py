"""Server-side voiceover parser service. Provider adapters may replace only the keyword strategy."""

from __future__ import annotations

import re
import shutil
import subprocess
import wave
from os import name as operating_system
from pathlib import Path
from urllib.parse import unquote, urlparse
from uuid import UUID, uuid5, NAMESPACE_URL

from .domain import AudioMetadata, ScriptSceneMarker, VoiceoverParseRequest, VoiceoverParseResult

STOP_WORDS = {"a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "is", "it", "of", "on", "or", "that", "the", "to", "was", "with"}


def resolve_voiceover_source(url: str, allowed_root: Path) -> Path:
    if not url.startswith("file://"):
        raise ValueError("Remote audio URLs are not supported. Upload an MP3 or WAV file with multipart form data.")
    parsed = urlparse(url)
    if parsed.netloc not in ("", "localhost"):
        raise ValueError("The audio file URL must point to an uploaded file on this server.")
    path = unquote(parsed.path)
    if operating_system == "nt" and len(path) > 2 and path[0] == "/" and path[2] == ":":
        path = path[1:]
    try:
        source = Path(path).resolve(strict=True)
        root = allowed_root.resolve(strict=True)
        source.relative_to(root)
    except (OSError, RuntimeError, ValueError) as error:
        raise ValueError("The audio path must be an existing uploaded file inside the server upload directory.") from error
    if not source.is_file():
        raise ValueError("The uploaded audio path is not a file.")
    if source.suffix.lower() not in {".mp3", ".wav"}:
        raise ValueError("audio must be MP3 or WAV")
    return source


def resolve_ffprobe() -> str:
    executable = shutil.which("ffprobe")
    candidates = [Path(executable)] if executable else []
    ffmpeg = shutil.which("ffmpeg")
    if ffmpeg:
        candidates.append(Path(ffmpeg).with_name("ffprobe.exe" if operating_system == "nt" else "ffprobe"))
    try:
        import imageio_ffmpeg

        bundled_ffmpeg = Path(imageio_ffmpeg.get_ffmpeg_exe())
        candidates.append(bundled_ffmpeg.with_name("ffprobe.exe" if operating_system == "nt" else "ffprobe"))
    except Exception:
        pass
    for candidate in candidates:
        if candidate.is_file():
            return str(candidate)
    raise RuntimeError(
        "MP3 metadata probing requires ffprobe, but it is unavailable in this runtime. Install FFmpeg with ffprobe; WAV files can still be processed without it."
    )


def _audio_metadata(source: Path) -> tuple[AudioMetadata, int]:
    suffix = source.suffix.lower()
    if suffix == ".wav":
        with wave.open(str(source), "rb") as audio:
            return AudioMetadata(sample_rate=audio.getframerate(), channels=audio.getnchannels(), format="wav"), int(audio.getnframes() * 1000 / audio.getframerate())
    if suffix != ".mp3":
        raise ValueError("audio must be MP3 or WAV")
    command = [resolve_ffprobe(), "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=sample_rate,channels,codec_name:format=duration", "-of", "default=noprint_wrappers=1", str(source)]
    try:
        output = subprocess.run(command, check=True, capture_output=True, text=True, timeout=30).stdout
    except FileNotFoundError as error:
        raise RuntimeError("ffprobe became unavailable while reading this MP3. Install FFmpeg with ffprobe and retry.") from error
    except subprocess.TimeoutExpired as error:
        raise RuntimeError("ffprobe timed out while reading this MP3. Check that the file is valid and retry.") from error
    except subprocess.CalledProcessError as error:
        details = (error.stderr or "").strip()[-1200:]
        raise ValueError(f"ffprobe could not read this MP3: {details or 'the file may be corrupt or contain no audio stream'}") from error
    values = dict(line.split("=", 1) for line in output.splitlines() if "=" in line)
    try:
        metadata = AudioMetadata(sample_rate=int(values["sample_rate"]), channels=int(values["channels"]), format="mp3")
        duration_ms = int(float(values["duration"]) * 1000)
    except (KeyError, TypeError, ValueError) as error:
        raise ValueError("ffprobe did not return valid MP3 duration, sample rate, and channel metadata.") from error
    return metadata, duration_ms


def _sentences(text: str) -> list[str]:
    items = [" ".join(part.split()) for part in re.split(r"(?<=[.!?…])\s+|\n{2,}", text.strip())]
    return [item for item in items if item] or [text.strip()]


def _keywords(text: str) -> list[str]:
    terms = re.findall(r"[A-Za-z][A-Za-z'-]{2,}", text.lower())
    seen: set[str] = set()
    return [word for word in terms if word not in STOP_WORDS and not (word in seen or seen.add(word))][:8]


def parse_voiceover(job_id: UUID, request: VoiceoverParseRequest, progress, allowed_root: Path) -> VoiceoverParseResult:
    progress(10, "Probing uploaded audio")
    if request.audio_file_url is None:
        raise ValueError("an audio_file_url or multipart audio_file is required")
    source = resolve_voiceover_source(str(request.audio_file_url), allowed_root)
    metadata, duration_ms = _audio_metadata(source)
    if duration_ms <= 0: raise ValueError("audio duration must be positive")
    progress(35, "Segmenting narration into scene blocks")
    sentences, word_counts = _sentences(request.script_text), []
    for sentence in _sentences(request.script_text): word_counts.append(max(1, len(sentence.split())))
    total_words, cursor, scenes = sum(word_counts), 0, []
    for index, (text, count) in enumerate(zip(sentences, word_counts)):
        end = duration_ms if index == len(sentences) - 1 else cursor + round(duration_ms * count / total_words)
        terms = _keywords(text) if request.options.extract_keywords else []
        scene_id = uuid5(NAMESPACE_URL, f"{job_id}:scene:{index}")
        prompt = f"Documentary visual for: {', '.join(terms)}" if terms else "Documentary visual matching the narration"
        scenes.append(ScriptSceneMarker(scene_id=scene_id, index=index, text=text, start_time_ms=cursor,
            end_time_ms=end, duration_ms=end - cursor, extracted_keywords=terms, suggested_visual_prompt=prompt))
        cursor = end
    progress(80, "Generating timeline markers")
    return VoiceoverParseResult(project_id=request.project_id, job_id=job_id, total_duration_ms=duration_ms,
        scenes=scenes, audio_metadata=metadata)
