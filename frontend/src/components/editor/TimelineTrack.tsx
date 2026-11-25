import type { DragEvent as ReactDragEvent, PointerEvent as ReactPointerEvent } from "react";
import { clipEndFrame, formatFrameTime, visibleClipFrames } from "./model";
import type { TimelineClip, TrackLane } from "./model";

interface TimelineRulerProps {
  widthPx: number;
  pixelsPerSecond: number;
  fps: number;
  totalFrames: number;
  onScrub: (frame: number) => void;
}

export function TimelineRuler({
  widthPx,
  pixelsPerSecond,
  fps,
  totalFrames,
  onScrub,
}: TimelineRulerProps) {
  const tickCount = Math.ceil(widthPx / pixelsPerSecond);

  function scrubFromPointer(event: ReactPointerEvent<HTMLDivElement>) {
    const bounds = event.currentTarget.getBoundingClientRect();
    const localX = Math.max(0, Math.min(widthPx, event.clientX - bounds.left));
    onScrub(Math.max(0, Math.min(totalFrames, Math.round((localX / pixelsPerSecond) * fps))));
  }

  function handlePointerDown(event: ReactPointerEvent<HTMLDivElement>) {
    if (event.button !== 0) return;
    event.currentTarget.setPointerCapture(event.pointerId);
    scrubFromPointer(event);
  }

  function handlePointerMove(event: ReactPointerEvent<HTMLDivElement>) {
    if (event.buttons & 1) scrubFromPointer(event);
  }

  return (
    <div
      className="browser-timeline-ruler"
      style={{ width: widthPx }}
      aria-label="Timeline ruler; click or drag to scrub the playhead"
      onPointerDown={handlePointerDown}
      onPointerMove={handlePointerMove}
    >
      {Array.from({ length: tickCount + 1 }, (_, second) => (
        <span
          key={second}
          className={`browser-ruler-tick${second % 5 === 0 ? " is-major" : ""}`}
          style={{ left: second * pixelsPerSecond }}
        >
          {second % 5 === 0 ? `00:${String(second).padStart(2, "0")}` : null}
        </span>
      ))}
    </div>
  );
}

interface TimelineTrackProps {
  lane: TrackLane;
  clips: TimelineClip[];
  widthPx: number;
  pixelsPerSecond: number;
  fps: number;
  selectedClipId: string | null;
  onSelectClip: (clipId: string) => void;
  onMoveClip: (clipId: string, lane: TrackLane, startFrame: number) => void;
  onScrub: (frame: number) => void;
}

export function TimelineTrack({
  lane,
  clips,
  widthPx,
  pixelsPerSecond,
  fps,
  selectedClipId,
  onSelectClip,
  onMoveClip,
  onScrub,
}: TimelineTrackProps) {
  const laneClips = clips.filter((clip) => clip.laneId === lane);

  function handleDrop(event: ReactDragEvent<HTMLDivElement>) {
    event.preventDefault();
    const clipId = event.dataTransfer.getData("application/x-blacktrim-clip-id");
    if (!clipId) return;
    const bounds = event.currentTarget.getBoundingClientRect();
    const localX = Math.max(0, event.clientX - bounds.left);
    onMoveClip(clipId, lane, Math.max(0, Math.round((localX / pixelsPerSecond) * fps)));
  }

  function handlePointerDown(event: ReactPointerEvent<HTMLDivElement>) {
    if (event.target !== event.currentTarget || event.button !== 0) return;
    const bounds = event.currentTarget.getBoundingClientRect();
    const localX = Math.max(0, Math.min(widthPx, event.clientX - bounds.left));
    onScrub(Math.round((localX / pixelsPerSecond) * fps));
  }

  return (
    <div
      className={`browser-track-lane lane-${lane}`}
      style={{
        width: widthPx,
        backgroundSize: `${pixelsPerSecond}px 100%`,
      }}
      onDragOver={(event) => event.preventDefault()}
      onDrop={handleDrop}
      onPointerDown={handlePointerDown}
      role="group"
      aria-label={`${lane === "visual" ? "Video and visual" : "Audio and voiceover"} track`}
    >
      {laneClips.map((clip) => {
        const left = (clip.timelineStartFrame / fps) * pixelsPerSecond;
        const width = (visibleClipFrames(clip) / fps) * pixelsPerSecond;
        const selected = clip.id === selectedClipId;
        const kindLabel = clip.sourceType === "video" ? "VIDEO" : clip.sourceType === "image" ? "IMAGE" : "AUDIO";

        return (
          <button
            key={clip.id}
            type="button"
            className={`browser-timeline-clip ${lane === "audio" ? "is-audio" : "is-visual"}${selected ? " is-selected" : ""}`}
            style={{ left, width: Math.max(30, width) }}
            draggable
            aria-pressed={selected}
            title={`${clip.name} · ${kindLabel} · ${formatFrameTime(clip.timelineStartFrame, fps)}–${formatFrameTime(clipEndFrame(clip), fps)}`}
            onClick={() => onSelectClip(clip.id)}
            onDragStart={(event) => {
              event.dataTransfer.effectAllowed = "move";
              event.dataTransfer.setData("application/x-blacktrim-clip-id", clip.id);
              onSelectClip(clip.id);
            }}
          >
            <span className="browser-clip-kind">{kindLabel}</span>
            <span className="browser-clip-name">{clip.name}</span>
          </button>
        );
      })}
    </div>
  );
}
