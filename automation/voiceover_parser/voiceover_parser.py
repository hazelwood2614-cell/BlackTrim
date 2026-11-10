"""Provider-neutral reference parser for audio-driven first-cut assembly.

Usage:
    python voiceover_parser.py input-manifest.json output-draft.json

The parser does not decode audio or call a provider.  It validates a local MP3/WAV reference plus
supplied sentence/word timing, turns that metadata into scene-safe blocks, and emits markers that a
timeline adapter can consume.  This keeps ElevenLabs/Gemini/OpenCut integrations outside the core.
"""

from __future__ import annotations

import json
import sys
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any, Iterable


class ManifestError(ValueError):
    """Raised when a caller provides an invalid or ambiguous voiceover manifest."""


@dataclass(frozen=True)
class TimedSentence:
    start_ms: int
    end_ms: int
    text: str
    scene_break: bool = False


@dataclass(frozen=True)
class SceneBlock:
    id: str
    start_ms: int
    end_ms: int
    text: str
    sentence_indices: list[int]


@dataclass(frozen=True)
class TimelineMarker:
    id: str
    kind: str
    timestamp_ms: int
    label: str
    scene_id: str


SUPPORTED_AUDIO_SUFFIXES = {".mp3", ".wav"}
DEFAULT_SILENCE_GAP_MS = 650
DEFAULT_MAX_SCENE_DURATION_MS = 9000
SENTENCE_ENDINGS = (".", "!", "?", "…")


def _integer(value: Any, field: str, index: int) -> int:
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ManifestError(f"sentence {index}: {field} must be a number")
    if value < 0 or int(value) != value:
        raise ManifestError(f"sentence {index}: {field} must be a non-negative integer millisecond")
    return int(value)


def _validate_sentences(rows: Iterable[dict[str, Any]]) -> list[TimedSentence]:
    sentences: list[TimedSentence] = []
    previous_end = 0
    for index, row in enumerate(rows):
        if not isinstance(row, dict):
            raise ManifestError(f"sentence {index}: expected an object")
        start_ms = _integer(row.get("start_ms"), "start_ms", index)
        end_ms = _integer(row.get("end_ms"), "end_ms", index)
        text = row.get("text")
        if not isinstance(text, str) or not text.strip():
            raise ManifestError(f"sentence {index}: text must be a non-empty string")
        if end_ms <= start_ms:
            raise ManifestError(f"sentence {index}: end_ms must be after start_ms")
        if start_ms < previous_end:
            raise ManifestError(f"sentence {index}: timing overlaps the previous sentence")
        sentences.append(TimedSentence(start_ms, end_ms, " ".join(text.split()), bool(row.get("scene_break", False))))
        previous_end = end_ms
    if not sentences:
        raise ManifestError("transcript must contain at least one sentence or word")
    return sentences


def _sentences_from_words(rows: Iterable[dict[str, Any]]) -> list[dict[str, Any]]:
    """Make conservative sentence records from word alignment when sentence alignment is unavailable."""
    words = list(rows)
    if not words:
        return []
    result: list[dict[str, Any]] = []
    current: list[dict[str, Any]] = []
    for word in words:
        current.append(word)
        token = word.get("text", "") if isinstance(word, dict) else ""
        if isinstance(token, str) and token.rstrip().endswith(SENTENCE_ENDINGS):
            result.append({"start_ms": current[0].get("start_ms"), "end_ms": current[-1].get("end_ms"),
                           "text": " ".join(str(item.get("text", "")).strip() for item in current)})
            current = []
    if current:
        result.append({"start_ms": current[0].get("start_ms"), "end_ms": current[-1].get("end_ms"),
                       "text": " ".join(str(item.get("text", "")).strip() for item in current)})
    return result


def parse_manifest(payload: dict[str, Any]) -> tuple[str, list[TimedSentence], int, int]:
    if payload.get("version") != 1:
        raise ManifestError("only manifest version 1 is supported")
    voiceover_path = payload.get("voiceover_path")
    if not isinstance(voiceover_path, str) or not voiceover_path.strip():
        raise ManifestError("voiceover_path must be a non-empty path or URI")
    suffix = Path(voiceover_path).suffix.lower()
    if suffix not in SUPPORTED_AUDIO_SUFFIXES:
        raise ManifestError("voiceover_path must reference an MP3 or WAV file")
    transcript = payload.get("transcript")
    if not isinstance(transcript, dict):
        raise ManifestError("transcript must be an object")
    rows = transcript.get("sentences") or _sentences_from_words(transcript.get("words") or [])
    if not isinstance(rows, list):
        raise ManifestError("transcript sentences or words must be an array")
    segmentation = payload.get("segmentation") or {}
    if not isinstance(segmentation, dict):
        raise ManifestError("segmentation must be an object")
    silence_gap_ms = int(segmentation.get("silence_gap_ms", DEFAULT_SILENCE_GAP_MS))
    max_scene_duration_ms = int(segmentation.get("max_scene_duration_ms", DEFAULT_MAX_SCENE_DURATION_MS))
    if silence_gap_ms < 0 or max_scene_duration_ms <= 0:
        raise ManifestError("segmentation durations must be positive")
    return voiceover_path, _validate_sentences(rows), silence_gap_ms, max_scene_duration_ms


def build_draft(payload: dict[str, Any]) -> dict[str, Any]:
    voiceover_path, sentences, silence_gap_ms, max_scene_duration_ms = parse_manifest(payload)
    scenes: list[SceneBlock] = []
    markers: list[TimelineMarker] = []
    start_index = 0

    def emit_scene(end_index: int) -> None:
        nonlocal start_index
        group = sentences[start_index:end_index + 1]
        scene_id = f"scene-{len(scenes) + 1:03d}"
        scene = SceneBlock(scene_id, group[0].start_ms, group[-1].end_ms,
                           " ".join(item.text for item in group), list(range(start_index, end_index + 1)))
        scenes.append(scene)
        markers.append(TimelineMarker(f"{scene_id}-start", "scene_start", scene.start_ms, "Scene start", scene_id))
        markers.append(TimelineMarker(f"{scene_id}-end", "scene_end", scene.end_ms, "Scene end", scene_id))
        start_index = end_index + 1

    for index, sentence in enumerate(sentences):
        next_sentence = sentences[index + 1] if index + 1 < len(sentences) else None
        if next_sentence is None:
            emit_scene(index)
            break
        gap_ms = next_sentence.start_ms - sentence.end_ms
        group_duration = sentence.end_ms - sentences[start_index].start_ms
        sentence_safe = sentence.text.rstrip().endswith(SENTENCE_ENDINGS)
        should_break = (
            sentence.scene_break
            or gap_ms >= silence_gap_ms
            or (sentence_safe and group_duration >= max_scene_duration_ms)
        )
        if should_break:
            emit_scene(index)

    for index, sentence in enumerate(sentences):
        owner = next(scene for scene in scenes if index in scene.sentence_indices)
        markers.append(TimelineMarker(f"sentence-{index + 1:03d}", "sentence", sentence.start_ms,
                                      sentence.text, owner.id))

    return {
        "schema_version": 1,
        "voiceover_path": voiceover_path,
        "scenes": [asdict(scene) for scene in scenes],
        "markers": [asdict(marker) for marker in sorted(markers, key=lambda marker: (marker.timestamp_ms, marker.id))],
    }


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print("usage: voiceover_parser.py input-manifest.json output-draft.json", file=sys.stderr)
        return 2
    try:
        source, destination = Path(argv[1]), Path(argv[2])
        draft = build_draft(json.loads(source.read_text(encoding="utf-8")))
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_text(json.dumps(draft, indent=2) + "\n", encoding="utf-8")
    except (OSError, json.JSONDecodeError, ManifestError) as exc:
        print(f"voiceover parser: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
