import { clipEndFrame, framesFromSeconds, visibleClipFrames } from "./model";
import type { TimelineClip } from "./model";

interface ClipInspectorProps {
  clip: TimelineClip | null;
  fps: number;
  playheadFrame: number;
  onTrimIn: (clipId: string, frames: number) => void;
  onTrimOut: (clipId: string, frames: number) => void;
  onSetPosition: (clipId: string, frame: number) => void;
  onNudge: (clipId: string, deltaFrames: number) => void;
  onSplit: (clipId: string) => void;
  onDelete: (clipId: string) => void;
}

function seconds(frameCount: number, fps: number): string {
  return (frameCount / fps).toFixed(2);
}

export function ClipInspector({
  clip,
  fps,
  playheadFrame,
  onTrimIn,
  onTrimOut,
  onSetPosition,
  onNudge,
  onSplit,
  onDelete,
}: ClipInspectorProps) {
  if (!clip) {
    return (
      <aside className="browser-clip-inspector">
        <div className="editor-panel-heading">
          <span className="editor-panel-kicker">INSPECTOR</span>
          <h3>Clip properties</h3>
        </div>
        <p className="editor-empty-inspector">Select a timeline clip to edit its timing.</p>
      </aside>
    );
  }

  const visibleFrames = visibleClipFrames(clip);
  const splitEnabled = playheadFrame > clip.timelineStartFrame && playheadFrame < clipEndFrame(clip);
  const trimInMax = Math.max(0, clip.sourceDurationFrames - clip.trimOutFrames - 1);
  const trimOutMax = Math.max(0, clip.sourceDurationFrames - clip.trimInFrames - 1);
  const typeLabel = clip.sourceType === "video" ? "Video" : clip.sourceType === "image" ? "Image" : "Audio";

  return (
    <aside className="browser-clip-inspector">
      <div className="editor-panel-heading">
        <span className="editor-panel-kicker">INSPECTOR</span>
        <h3>Clip properties</h3>
      </div>

      <div className="inspector-media-summary">
        <span className={`media-type-mark mark-${clip.sourceType}`} aria-hidden="true">
          {clip.sourceType === "audio" ? "♫" : clip.sourceType === "image" ? "▧" : "▶"}
        </span>
        <div>
          <strong title={clip.name}>{clip.name}</strong>
          <span>{typeLabel} · {visibleFrames} frames</span>
        </div>
      </div>

      <label className="editor-number-field">
        <span>Timeline position (seconds)</span>
        <input
          type="number"
          min="0"
          step={(1 / fps).toFixed(4)}
          value={seconds(clip.timelineStartFrame, fps)}
          onChange={(event) => onSetPosition(clip.id, framesFromSeconds(Number(event.target.value), fps))}
        />
      </label>

      <div className="inspector-nudge-row" aria-label="Nudge clip position">
        <button type="button" className="editor-button editor-button-subtle" onClick={() => onNudge(clip.id, -fps)}>
          − 1 sec
        </button>
        <button type="button" className="editor-button editor-button-subtle" onClick={() => onNudge(clip.id, fps)}>
          + 1 sec
        </button>
      </div>

      <div className="editor-inspector-divider" />
      <span className="editor-control-section-title">Source trim</span>

      <label className="editor-number-field">
        <span>Trim in (seconds)</span>
        <input
          type="number"
          min="0"
          max={seconds(trimInMax, fps)}
          step={(1 / fps).toFixed(4)}
          value={seconds(clip.trimInFrames, fps)}
          onChange={(event) => onTrimIn(clip.id, Math.min(trimInMax, framesFromSeconds(Number(event.target.value), fps)))}
        />
      </label>

      <label className="editor-number-field">
        <span>Trim out (seconds)</span>
        <input
          type="number"
          min="0"
          max={seconds(trimOutMax, fps)}
          step={(1 / fps).toFixed(4)}
          value={seconds(clip.trimOutFrames, fps)}
          onChange={(event) => onTrimOut(clip.id, Math.min(trimOutMax, framesFromSeconds(Number(event.target.value), fps)))}
        />
      </label>

      <div className="inspector-duration-row">
        <span>Active duration</span>
        <strong>{seconds(visibleFrames, fps)} sec</strong>
      </div>

      <div className="editor-inspector-divider" />
      <div className="inspector-actions">
        <button
          type="button"
          className="editor-button editor-button-primary"
          disabled={!splitEnabled}
          onClick={() => onSplit(clip.id)}
        >
          Split at playhead
        </button>
        <button type="button" className="editor-button editor-button-danger" onClick={() => onDelete(clip.id)}>
          Delete clip
        </button>
      </div>
    </aside>
  );
}
