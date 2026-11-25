import { clipEndFrame, framesFromSeconds, visibleClipFrames } from "./model";
import type { TimelineClip } from "./model";

type EditableClipProperty = "gain" | "pan" | "fadeInFrames" | "fadeOutFrames" | "speed";

interface ClipInspectorProps {
  clip: TimelineClip | null;
  selectedCount: number;
  fps: number;
  playheadFrame: number;
  onTrimIn: (clipId: string, frames: number) => void;
  onTrimOut: (clipId: string, frames: number) => void;
  onSetPosition: (clipId: string, frame: number) => void;
  onNudge: (clipId: string, deltaFrames: number) => void;
  onSplit: (clipId: string) => void;
  onUpdateClip: (clipId: string, property: EditableClipProperty, value: number) => void;
  onDeleteSelected: () => void;
}

function seconds(frameCount: number, fps: number): string {
  return (frameCount / fps).toFixed(2);
}

function decibels(gain: number): string {
  if (gain <= 0) return "−∞ dB";
  return `${(20 * Math.log10(gain)).toFixed(1)} dB`;
}

export function ClipInspector({
  clip,
  selectedCount,
  fps,
  playheadFrame,
  onTrimIn,
  onTrimOut,
  onSetPosition,
  onNudge,
  onSplit,
  onUpdateClip,
  onDeleteSelected,
}: ClipInspectorProps) {
  if (!clip) {
    return (
      <aside className="browser-clip-inspector">
        <div className="editor-panel-heading">
          <span className="editor-panel-kicker">INSPECTOR</span>
          <h3>Clip properties</h3>
        </div>
        <p className="editor-empty-inspector">Select a timeline clip to edit timing, speed, or audio mix.</p>
      </aside>
    );
  }

  const visibleFrames = visibleClipFrames(clip);
  const splitEnabled = playheadFrame > clip.timelineStartFrame && playheadFrame < clipEndFrame(clip);
  const trimInMax = Math.max(0, clip.sourceDurationFrames - clip.trimOutFrames - 1);
  const trimOutMax = Math.max(0, clip.sourceDurationFrames - clip.trimInFrames - 1);
  const typeLabel = clip.sourceType === "video" ? "Video" : clip.sourceType === "image" ? "Image" : "Audio";
  const hasAudio = clip.sourceType !== "image";

  return (
    <aside className="browser-clip-inspector">
      <div className="editor-panel-heading">
        <span className="editor-panel-kicker">INSPECTOR{selectedCount > 1 ? ` · ${selectedCount} SELECTED` : ""}</span>
        <h3>Clip properties</h3>
      </div>

      <div className="inspector-media-summary">
        <span className={`media-type-mark mark-${clip.sourceType}`} aria-hidden="true">
          {clip.sourceType === "audio" ? "♫" : clip.sourceType === "image" ? "▧" : "▶"}
        </span>
        <div>
          <strong title={clip.name}>{clip.name}</strong>
          <span>{typeLabel} · {seconds(visibleFrames, fps)} sec · {selectedCount > 1 ? "primary clip" : `${visibleFrames} frames`}</span>
        </div>
      </div>

      {selectedCount > 1 && <p className="inspector-selection-note">Timing and mix controls edit the primary clip. Delete removes all {selectedCount} selected clips.</p>}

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

      <div className="inspector-nudge-row" aria-label="Nudge selected clip group">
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
      <span className="editor-control-section-title">Speed</span>
      <label className="inspector-range-field">
        <span><span>Playback speed</span><output>{clip.speed.toFixed(2).replace(/0+$/, "").replace(/\.$/, "")}×</output></span>
        <input
          type="range"
          min="0.5"
          max="2"
          step="0.05"
          value={clip.speed}
          onChange={(event) => onUpdateClip(clip.id, "speed", Number(event.target.value))}
          aria-label="Clip playback speed"
        />
        <small>Duration updates with the source trim. Speeds that collide with another clip are rejected.</small>
      </label>

      <div className="editor-inspector-divider" />
      <span className="editor-control-section-title">Audio mix</span>
      <label className={`inspector-range-field${hasAudio ? "" : " is-disabled"}`}>
        <span><span>Gain</span><output>{clip.gain.toFixed(2)}× · {decibels(clip.gain)}</output></span>
        <input
          type="range"
          min="0"
          max="4"
          step="0.05"
          value={clip.gain}
          disabled={!hasAudio}
          onChange={(event) => onUpdateClip(clip.id, "gain", Number(event.target.value))}
          aria-label="Clip gain"
        />
      </label>
      <label className={`inspector-range-field${hasAudio ? "" : " is-disabled"}`}>
        <span><span>Stereo pan</span><output>{clip.pan < 0 ? `${Math.round(-clip.pan * 100)}% L` : clip.pan > 0 ? `${Math.round(clip.pan * 100)}% R` : "Center"}</output></span>
        <input
          type="range"
          min="-1"
          max="1"
          step="0.05"
          value={clip.pan}
          disabled={!hasAudio}
          onChange={(event) => onUpdateClip(clip.id, "pan", Number(event.target.value))}
          aria-label="Clip stereo pan"
        />
      </label>
      <label className={`inspector-range-field${hasAudio ? "" : " is-disabled"}`}>
        <span><span>Fade in</span><output>{seconds(clip.fadeInFrames, fps)} sec</output></span>
        <input
          type="range"
          min="0"
          max={visibleFrames}
          step="1"
          value={Math.min(visibleFrames, clip.fadeInFrames)}
          disabled={!hasAudio}
          onChange={(event) => onUpdateClip(clip.id, "fadeInFrames", Number(event.target.value))}
          aria-label="Clip fade in duration"
        />
      </label>
      <label className={`inspector-range-field${hasAudio ? "" : " is-disabled"}`}>
        <span><span>Fade out</span><output>{seconds(clip.fadeOutFrames, fps)} sec</output></span>
        <input
          type="range"
          min="0"
          max={visibleFrames}
          step="1"
          value={Math.min(visibleFrames, clip.fadeOutFrames)}
          disabled={!hasAudio}
          onChange={(event) => onUpdateClip(clip.id, "fadeOutFrames", Number(event.target.value))}
          aria-label="Clip fade out duration"
        />
      </label>
      {!hasAudio && <small className="inspector-audio-note">Audio mixing controls are available for video and audio clips.</small>}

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
        <button type="button" className="editor-button editor-button-danger" onClick={onDeleteSelected}>
          {selectedCount > 1 ? `Delete ${selectedCount} clips` : "Delete clip"}
        </button>
      </div>
    </aside>
  );
}
