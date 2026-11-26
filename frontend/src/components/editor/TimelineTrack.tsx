import type { DragEvent as ReactDragEvent, PointerEvent as ReactPointerEvent } from "react";
import { clipEndFrame, formatFrameTime, visibleClipFrames } from "./model";
import type { ClipSelectionModifiers, TimelineClip, TrackLane, TrackType } from "./model";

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
  trackId: string;
  trackType: TrackType;
  clips: TimelineClip[];
  widthPx: number;
  pixelsPerSecond: number;
  fps: number;
  selectedClipIds: string[];
  primaryClipId: string | null;
  onSelectClip: (clipId: string, modifiers: ClipSelectionModifiers) => void;
  onMoveClip: (clipId: string, lane: TrackLane, startFrame: number) => void;
  onScrub: (frame: number) => void;
}

export function TimelineTrack({
  trackId,
  trackType,
  clips,
  widthPx,
  pixelsPerSecond,
  fps,
  selectedClipIds,
  primaryClipId,
  onSelectClip,
  onMoveClip,
  onScrub,
}: TimelineTrackProps) {
  const laneClips = clips
    .filter((clip) => clip.laneId === trackId)
    .sort((a, b) => a.timelineStartFrame - b.timelineStartFrame);

  function select(clipId: string, toggle = false, extend = false) {
    onSelectClip(clipId, { toggle, extend, laneClipIds: laneClips.map((clip) => clip.id) });
  }

  function handleDrop(event: ReactDragEvent<HTMLDivElement>) {
    event.preventDefault();
    const clipId = event.dataTransfer.getData("application/x-blacktrim-clip-id");
    if (!clipId) return;
    const bounds = event.currentTarget.getBoundingClientRect();
    const localX = Math.max(0, event.clientX - bounds.left);
    onMoveClip(clipId, trackId, Math.max(0, Math.round((localX / pixelsPerSecond) * fps)));
  }

  function handlePointerDown(event: ReactPointerEvent<HTMLDivElement>) {
    if (event.target !== event.currentTarget || event.button !== 0) return;
    const bounds = event.currentTarget.getBoundingClientRect();
    const localX = Math.max(0, Math.min(widthPx, event.clientX - bounds.left));
    onScrub(Math.round((localX / pixelsPerSecond) * fps));
  }

  return (
    <div
      className={`browser-track-lane lane-${trackType}`}
      style={{
        width: widthPx,
        backgroundSize: `${pixelsPerSecond}px 100%`,
      }}
      onDragOver={(event) => event.preventDefault()}
      onDrop={handleDrop}
      onPointerDown={handlePointerDown}
      role="group"
      aria-label={`${trackType === "visual" ? "Video and visual" : "Audio and voiceover"} track ${trackId}`}
    >
      {laneClips.map((clip) => {
        const left = (clip.timelineStartFrame / fps) * pixelsPerSecond;
        const width = (visibleClipFrames(clip) / fps) * pixelsPerSecond;
        const selected = selectedClipIds.includes(clip.id);
        const primary = clip.id === primaryClipId;
        const kindLabel = clip.sourceType === "video" ? "VIDEO" : clip.sourceType === "image" ? "IMAGE" : "AUDIO";

        return (
          <button
            key={clip.id}
            type="button"
            className={`browser-timeline-clip ${trackType === "audio" ? "is-audio" : "is-visual"}${selected ? " is-selected" : ""}${primary ? " is-primary" : ""}`}
            style={{ left, width: Math.max(30, width) }}
            draggable
            aria-pressed={selected}
            aria-label={`${selected ? "Selected" : "Select"} ${kindLabel.toLowerCase()} clip ${clip.name}${clip.speed !== 1 ? `, speed ${clip.speed} times` : ""}`}
            title={`${clip.name} · ${kindLabel} · ${formatFrameTime(clip.timelineStartFrame, fps)}–${formatFrameTime(clipEndFrame(clip), fps)}`}
            onClick={(event) => select(clip.id, event.ctrlKey || event.metaKey, event.shiftKey)}
            onDragStart={(event) => {
              event.dataTransfer.effectAllowed = "move";
              event.dataTransfer.setData("application/x-blacktrim-clip-id", clip.id);
              if (!selected) select(clip.id);
            }}
          >
            <span className="browser-clip-kind">{kindLabel}</span>
            <span className="browser-clip-name">{clip.name}</span>
            {clip.speed !== 1 && <span className="browser-clip-speed">{clip.speed.toFixed(2).replace(/0+$/, "").replace(/\.$/, "")}×</span>}
          </button>
        );
      })}
    </div>
  );
}
