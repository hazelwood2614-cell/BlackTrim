import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { ChangeEvent } from "react";
import { TutorialDropdown } from "../TutorialDropdown";
import { EDITOR_TUTORIALS } from "../tutorialContent";
import { ClipInspector } from "./ClipInspector";
import { PreviewPlayer } from "./PreviewPlayer";
import {
  canPlaceClip,
  canPlaceGroup,
  clipEndFrame,
  EDITOR_FPS,
  EDITOR_TRACKS,
  formatFrameTime,
  sourceFrameAtTimelineFrame,
  visibleClipFrames,
} from "./model";
import type { ClipPlacement, ClipSelectionModifiers, ClipSelectionState, MediaAsset, MediaType, TimelineClip, TrackLane } from "./model";
import { TimelineRuler, TimelineTrack } from "./TimelineTrack";

interface BrowserEditorProps {
  isActive: boolean;
}

const FALLBACK_MEDIA_SECONDS = 10;
const STILL_IMAGE_SECONDS = 5;

function detectMediaType(file: File): MediaType | null {
  const mime = file.type.toLowerCase();
  const extension = file.name.split(".").pop()?.toLowerCase() ?? "";
  if (mime.startsWith("video/") || ["mp4", "mov", "webm", "m4v", "mkv"].includes(extension)) return "video";
  if (mime.startsWith("image/") || ["png", "jpg", "jpeg", "webp", "gif", "bmp"].includes(extension)) return "image";
  if (mime.startsWith("audio/") || ["mp3", "wav", "m4a", "aac", "ogg", "flac"].includes(extension)) return "audio";
  return null;
}

function readMediaDurationFrames(url: string, type: MediaType): Promise<number> {
  if (type === "image") return Promise.resolve(STILL_IMAGE_SECONDS * EDITOR_FPS);

  return new Promise((resolve) => {
    const media: HTMLMediaElement = type === "video"
      ? document.createElement("video")
      : document.createElement("audio");
    media.preload = "metadata";
    let finished = false;

    const finish = (seconds: number) => {
      if (finished) return;
      finished = true;
      window.clearTimeout(timeoutId);
      media.removeEventListener("loadedmetadata", onMetadata);
      media.removeEventListener("error", onError);
      media.removeAttribute("src");
      media.load();
      const safeDuration = Number.isFinite(seconds) && seconds > 0 ? seconds : FALLBACK_MEDIA_SECONDS;
      resolve(Math.max(1, Math.round(safeDuration * EDITOR_FPS)));
    };
    const onMetadata = () => finish(media.duration);
    const onError = () => finish(FALLBACK_MEDIA_SECONDS);
    const timeoutId = window.setTimeout(() => finish(FALLBACK_MEDIA_SECONDS), 10000);

    media.addEventListener("loadedmetadata", onMetadata, { once: true });
    media.addEventListener("error", onError, { once: true });
    media.src = url;
    media.load();
  });
}

function laneForMedia(type: MediaType): TrackLane {
  return type === "audio" ? "audio" : "visual";
}

function makeClip(asset: MediaAsset, timelineStartFrame: number): TimelineClip {
  return {
    id: crypto.randomUUID(),
    assetId: asset.id,
    name: asset.name,
    laneId: laneForMedia(asset.sourceType),
    sourceUrl: asset.sourceUrl,
    sourceType: asset.sourceType,
    timelineStartFrame,
    sourceStartFrame: 0,
    sourceDurationFrames: asset.durationFrames,
    trimInFrames: 0,
    trimOutFrames: 0,
    gain: 1,
    pan: 0,
    fadeInFrames: 0,
    fadeOutFrames: 0,
    speed: 1,
  };
}

export function BrowserEditor({ isActive }: BrowserEditorProps) {
  const [assets, setAssets] = useState<MediaAsset[]>([]);
  const [clips, setClips] = useState<TimelineClip[]>([]);
  const [selection, setSelection] = useState<ClipSelectionState>({
    selectedClipIds: [],
    primaryClipId: null,
    anchorClipId: null,
  });
  const [playheadFrame, setPlayheadFrame] = useState(0);
  const [pixelsPerSecond, setPixelsPerSecond] = useState(84);
  const [isPlaying, setIsPlaying] = useState(false);
  const [notice, setNotice] = useState("Import local media, then add items to the timeline.");
  const [mediaError, setMediaError] = useState("");
  const ownedUrlsRef = useRef(new Set<string>());
  const mountedRef = useRef(false);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      for (const url of ownedUrlsRef.current) URL.revokeObjectURL(url);
      ownedUrlsRef.current.clear();
    };
  }, []);

  useEffect(() => {
    if (!isActive) setIsPlaying(false);
  }, [isActive]);

  const totalFrames = useMemo(() => Math.max(
    EDITOR_FPS * 10,
    ...clips.map(clipEndFrame)
  ), [clips]);
  const totalSeconds = Math.max(10, Math.ceil(totalFrames / EDITOR_FPS));
  const timelineWidthPx = Math.max(720, totalSeconds * pixelsPerSecond);
  const selectedClip = useMemo(
    () => clips.find((clip) => clip.id === selection.primaryClipId)
      ?? clips.find((clip) => selection.selectedClipIds.includes(clip.id))
      ?? null,
    [clips, selection]
  );
  const selectedClipIds = selection.selectedClipIds;

  const handleSelectClip = useCallback((clipId: string, modifiers?: ClipSelectionModifiers) => {
    setSelection((current) => {
      if (modifiers?.extend) {
        const anchorId = current.anchorClipId && modifiers.laneClipIds.includes(current.anchorClipId)
          ? current.anchorClipId
          : current.primaryClipId && modifiers.laneClipIds.includes(current.primaryClipId)
            ? current.primaryClipId
            : clipId;
        const anchorIndex = modifiers.laneClipIds.indexOf(anchorId);
        const clickedIndex = modifiers.laneClipIds.indexOf(clipId);
        if (anchorIndex >= 0 && clickedIndex >= 0) {
          const range = modifiers.laneClipIds.slice(Math.min(anchorIndex, clickedIndex), Math.max(anchorIndex, clickedIndex) + 1);
          return { selectedClipIds: range, primaryClipId: clipId, anchorClipId: anchorId };
        }
      }

      if (modifiers?.toggle) {
        const selected = current.selectedClipIds.includes(clipId);
        const nextIds = selected
          ? current.selectedClipIds.filter((id) => id !== clipId)
          : [...current.selectedClipIds, clipId];
        const nextPrimary = selected
          ? (current.primaryClipId === clipId ? nextIds[nextIds.length - 1] ?? null : current.primaryClipId)
          : clipId;
        return {
          selectedClipIds: nextIds,
          primaryClipId: nextPrimary,
          anchorClipId: selected && current.anchorClipId === clipId ? nextPrimary : (current.anchorClipId ?? clipId),
        };
      }

      return { selectedClipIds: [clipId], primaryClipId: clipId, anchorClipId: clipId };
    });
  }, []);

  useEffect(() => {
    setPlayheadFrame((frame) => Math.min(frame, totalFrames));
  }, [totalFrames]);

  const handlePlayheadChange = useCallback((frame: number) => {
    setPlayheadFrame(Math.max(0, Math.min(totalFrames, Math.floor(frame))));
  }, [totalFrames]);

  const stopPlayback = useCallback(() => setIsPlaying(false), []);

  const handleScrub = useCallback((frame: number) => {
    setIsPlaying(false);
    handlePlayheadChange(frame);
  }, [handlePlayheadChange]);

  const handlePlaybackToggle = useCallback(() => {
    if (!isPlaying && playheadFrame >= totalFrames) setPlayheadFrame(0);
    setIsPlaying((playing) => !playing);
    setMediaError("");
  }, [isPlaying, playheadFrame, totalFrames]);

  async function handleMediaImport(event: ChangeEvent<HTMLInputElement>) {
    const files = Array.from(event.target.files ?? []);
    event.currentTarget.value = "";
    if (!files.length) return;

    setNotice(`Reading metadata for ${files.length} item${files.length === 1 ? "" : "s"}…`);
    let added = 0;
    for (const file of files) {
      const sourceType = detectMediaType(file);
      if (!sourceType) {
        setNotice(`Skipped unsupported file: ${file.name}`);
        continue;
      }

      const sourceUrl = URL.createObjectURL(file);
      ownedUrlsRef.current.add(sourceUrl);
      const durationFrames = await readMediaDurationFrames(sourceUrl, sourceType);
      if (!mountedRef.current) return;

      const asset: MediaAsset = {
        id: crypto.randomUUID(),
        name: file.name,
        sourceUrl,
        sourceType,
        durationFrames,
        fileSizeBytes: file.size,
      };
      setAssets((current) => [...current, asset]);
      added += 1;
    }
    if (mountedRef.current) {
      setNotice(added ? `Imported ${added} media item${added === 1 ? "" : "s"}. Add items to the timeline when ready.` : "No supported media files were imported.");
    }
  }

  function handleAddToTimeline(asset: MediaAsset) {
    const lane = laneForMedia(asset.sourceType);
    const laneEnd = clips
      .filter((clip) => clip.laneId === lane)
      .reduce((end, clip) => Math.max(end, clipEndFrame(clip)), 0);
    const clip = makeClip(asset, laneEnd);
    setClips((current) => [...current, clip]);
    setSelection({ selectedClipIds: [clip.id], primaryClipId: clip.id, anchorClipId: clip.id });
    setNotice(`Added ${asset.name} to the ${lane === "visual" ? "Video / Visual" : "Audio / Voiceover"} track.`);
  }

  function handleRemoveAsset(asset: MediaAsset) {
    URL.revokeObjectURL(asset.sourceUrl);
    ownedUrlsRef.current.delete(asset.sourceUrl);
    setAssets((current) => current.filter((item) => item.id !== asset.id));
    setClips((current) => current.filter((clip) => clip.assetId !== asset.id));
    const removedClipIds = new Set(clips.filter((clip) => clip.assetId === asset.id).map((clip) => clip.id));
    setSelection((current) => {
      const nextIds = current.selectedClipIds.filter((id) => !removedClipIds.has(id));
      const nextPrimary = current.primaryClipId && nextIds.includes(current.primaryClipId)
        ? current.primaryClipId
        : nextIds[nextIds.length - 1] ?? null;
      return {
        selectedClipIds: nextIds,
        primaryClipId: nextPrimary,
        anchorClipId: current.anchorClipId && nextIds.includes(current.anchorClipId) ? current.anchorClipId : nextPrimary,
      };
    });
    setNotice(`Removed ${asset.name} from this browser session.`);
  }

  function handleMoveClip(clipId: string, targetLane: TrackLane, targetStartFrame: number) {
    const clip = clips.find((item) => item.id === clipId);
    if (!clip) return;
    if (laneForMedia(clip.sourceType) !== targetLane) {
      setNotice("Video and image clips belong on the visual track; audio clips belong on the audio track.");
      return;
    }

    const movingIds = selectedClipIds.includes(clipId) ? selectedClipIds : [clipId];
    if (movingIds.length > 1 && targetLane !== clip.laneId) {
      setNotice("Move a multi-clip selection along its current tracks to preserve relative track positions.");
      return;
    }
    const startFrame = Math.max(0, Math.floor(targetStartFrame));
    const deltaFrames = startFrame - clip.timelineStartFrame;
    const placements: ClipPlacement[] = movingIds.flatMap((id) => {
      const movingClip = clips.find((item) => item.id === id);
      if (!movingClip) return [];
      return [{
        clipId: movingClip.id,
        laneId: movingClip.id === clipId ? targetLane : movingClip.laneId,
        timelineStartFrame: movingClip.timelineStartFrame + deltaFrames,
      }];
    });
    if (placements.some((placement) => {
      const movingClip = clips.find((item) => item.id === placement.clipId);
      return !movingClip || laneForMedia(movingClip.sourceType) !== placement.laneId;
    }) || !canPlaceGroup(clips, placements)) {
      setNotice("That position overlaps another clip on this track.");
      return;
    }
    const placementById = new Map(placements.map((placement) => [placement.clipId, placement]));
    setClips((current) => current.map((item) => {
      const placement = placementById.get(item.id);
      return placement ? { ...item, laneId: placement.laneId, timelineStartFrame: placement.timelineStartFrame } : item;
    }));
    setNotice(movingIds.length > 1
      ? `Moved ${movingIds.length} clips together to ${formatFrameTime(startFrame)}.`
      : `Moved ${clip.name} to ${formatFrameTime(startFrame)}.`);
  }

  function handleSetPosition(clipId: string, frame: number) {
    const clip = clips.find((item) => item.id === clipId);
    if (clip) handleMoveClip(clipId, clip.laneId, frame);
  }

  function handleNudge(clipId: string, deltaFrames: number) {
    const clip = clips.find((item) => item.id === clipId);
    if (clip) handleMoveClip(clipId, clip.laneId, clip.timelineStartFrame + deltaFrames);
  }

  function handleTrimIn(clipId: string, frames: number) {
    setClips((current) => current.map((clip) => {
      if (clip.id !== clipId) return clip;
      const maxTrim = Math.max(0, clip.sourceDurationFrames - clip.trimOutFrames - 1);
      const updated = { ...clip, trimInFrames: Math.max(0, Math.min(maxTrim, Math.floor(frames))) };
      const duration = visibleClipFrames(updated);
      return {
        ...updated,
        fadeInFrames: Math.min(updated.fadeInFrames, duration),
        fadeOutFrames: Math.min(updated.fadeOutFrames, duration),
      };
    }));
  }

  function handleTrimOut(clipId: string, frames: number) {
    setClips((current) => current.map((clip) => {
      if (clip.id !== clipId) return clip;
      const maxTrim = Math.max(0, clip.sourceDurationFrames - clip.trimInFrames - 1);
      const updated = { ...clip, trimOutFrames: Math.max(0, Math.min(maxTrim, Math.floor(frames))) };
      const duration = visibleClipFrames(updated);
      return {
        ...updated,
        fadeInFrames: Math.min(updated.fadeInFrames, duration),
        fadeOutFrames: Math.min(updated.fadeOutFrames, duration),
      };
    }));
  }

  function handleUpdateClip(
    clipId: string,
    property: "gain" | "pan" | "fadeInFrames" | "fadeOutFrames" | "speed",
    value: number
  ) {
    const clip = clips.find((item) => item.id === clipId);
    if (!clip) return;
    let safeValue = value;
    if (property === "gain") safeValue = Math.max(0, Math.min(4, value));
    if (property === "pan") safeValue = Math.max(-1, Math.min(1, value));
    if (property === "speed") safeValue = Math.max(0.5, Math.min(2, value));
    if (property === "fadeInFrames" || property === "fadeOutFrames") {
      safeValue = Math.max(0, Math.min(visibleClipFrames(clip), Math.round(value)));
    }

    if (property === "speed") {
      const updated = { ...clip, speed: safeValue };
      if (!canPlaceClip(clips, clip.id, clip.laneId, clip.timelineStartFrame, visibleClipFrames(updated))) {
        setNotice("That speed would extend the clip into another clip on its track. Move the clip or adjust its trim first.");
        return;
      }
      const duration = visibleClipFrames(updated);
      updated.fadeInFrames = Math.min(updated.fadeInFrames, duration);
      updated.fadeOutFrames = Math.min(updated.fadeOutFrames, duration);
      setClips((current) => current.map((item) => item.id === clipId ? updated : item));
      return;
    }

    setClips((current) => current.map((item) => item.id === clipId ? { ...item, [property]: safeValue } : item));
  }

  function handleSplit(clipId: string) {
    const clip = clips.find((item) => item.id === clipId);
    if (!clip) return;
    const offsetFrames = playheadFrame - clip.timelineStartFrame;
    const visibleFrames = visibleClipFrames(clip);
    if (offsetFrames <= 0 || offsetFrames >= visibleFrames) return;

    const sourceCutFrame = sourceFrameAtTimelineFrame(clip, playheadFrame);
    const sourceEndFrame = clip.sourceStartFrame + clip.sourceDurationFrames - clip.trimOutFrames;
    const headSourceDuration = sourceCutFrame - clip.sourceStartFrame;
    const tailSourceDuration = sourceEndFrame - sourceCutFrame;
    if (headSourceDuration <= clip.trimInFrames || tailSourceDuration <= 0) return;
    const head: TimelineClip = {
      ...clip,
      sourceDurationFrames: headSourceDuration,
      trimOutFrames: 0,
      fadeOutFrames: 0,
    };
    const tail: TimelineClip = {
      ...clip,
      id: crypto.randomUUID(),
      name: `${clip.name} (split)`,
      timelineStartFrame: playheadFrame,
      sourceStartFrame: sourceCutFrame,
      sourceDurationFrames: tailSourceDuration,
      trimInFrames: 0,
      trimOutFrames: 0,
      fadeInFrames: 0,
    };

    setClips((current) => current.flatMap((item) => item.id === clipId ? [head, tail] : [item]));
    setSelection({ selectedClipIds: [tail.id], primaryClipId: tail.id, anchorClipId: tail.id });
    setNotice(`Split ${clip.name} at ${formatFrameTime(playheadFrame)}.`);
  }

  function handleDeleteSelected() {
    if (!selectedClipIds.length) return;
    const removedCount = selectedClipIds.length;
    const removedIds = new Set(selectedClipIds);
    setClips((current) => current.filter((clip) => !removedIds.has(clip.id)));
    setSelection({ selectedClipIds: [], primaryClipId: null, anchorClipId: null });
    setNotice(`Deleted ${removedCount} selected clip${removedCount === 1 ? "" : "s"}.`);
  }

  return (
    <section className="browser-editor-shell" aria-labelledby="browser-editor-title">
      <div className="browser-editor-header">
        <div>
          <p className="eyebrow">LOCAL BROWSER WORKSPACE · PHASE 2</p>
          <h2 id="browser-editor-title">Video Editor</h2>
          <p>Import media, arrange clips, trim source ranges, and preview against the timeline playhead.</p>
        </div>
        <TutorialDropdown label="Editor Help" tutorials={EDITOR_TUTORIALS} />
      </div>

      <div className="browser-editor-top-grid">
        <section className="browser-media-panel" aria-labelledby="browser-media-title">
          <div className="editor-panel-heading">
            <div>
              <span className="editor-panel-kicker">PROJECT MEDIA</span>
              <h3 id="browser-media-title">Media library</h3>
            </div>
            <label className="editor-import-button">
              <span>＋ Import media</span>
              <input
                type="file"
                accept="video/*,image/*,audio/*,.mp4,.mov,.webm,.m4v,.mp3,.wav,.m4a,.png,.jpg,.jpeg,.webp"
                multiple
                onChange={handleMediaImport}
                aria-label="Import local video, image, or audio files"
              />
            </label>
          </div>

          <div className="browser-media-list">
            {!assets.length ? (
              <div className="browser-media-empty">
                <span aria-hidden="true">＋</span>
                <strong>No media yet</strong>
                <p>Import local video, images, or audio to start.</p>
              </div>
            ) : assets.map((asset) => (
              <article className="browser-media-item" key={asset.id}>
                <span className={`media-type-mark mark-${asset.sourceType}`} aria-hidden="true">
                  {asset.sourceType === "audio" ? "♫" : asset.sourceType === "image" ? "▧" : "▶"}
                </span>
                <div className="browser-media-copy">
                  <strong title={asset.name}>{asset.name}</strong>
                  <span>{asset.sourceType} · {(asset.durationFrames / EDITOR_FPS).toFixed(1)} sec</span>
                </div>
                <button type="button" className="editor-icon-button" onClick={() => handleAddToTimeline(asset)} aria-label={`Add ${asset.name} to timeline`} title="Add to timeline">＋</button>
                <button type="button" className="editor-icon-button is-remove" onClick={() => handleRemoveAsset(asset)} aria-label={`Remove ${asset.name}`} title="Remove media">×</button>
              </article>
            ))}
          </div>
          <p className="browser-media-note">Files stay in this browser session; no upload is made.</p>
        </section>

        <PreviewPlayer
          clips={clips}
          playheadFrame={playheadFrame}
          totalFrames={totalFrames}
          fps={EDITOR_FPS}
          isPlaying={isActive && isPlaying}
          onPlayheadChange={handlePlayheadChange}
          onScrub={handleScrub}
          onTogglePlayback={handlePlaybackToggle}
          onPlaybackEnd={stopPlayback}
          onPlaybackIssue={setMediaError}
        />

        <ClipInspector
          clip={selectedClip}
          selectedCount={selectedClipIds.length}
          fps={EDITOR_FPS}
          playheadFrame={playheadFrame}
          onTrimIn={handleTrimIn}
          onTrimOut={handleTrimOut}
          onSetPosition={handleSetPosition}
          onNudge={handleNudge}
          onSplit={handleSplit}
          onUpdateClip={handleUpdateClip}
          onDeleteSelected={handleDeleteSelected}
        />
      </div>

      <section className="browser-timeline-panel" aria-label="Multitrack timeline">
        <div className="browser-timeline-toolbar">
          <div>
            <span className="editor-panel-kicker">EDITING</span>
            <h3>Timeline</h3>
          </div>
          <div className="timeline-zoom-control">
            <label htmlFor="browser-timeline-zoom">Zoom</label>
            <input
              id="browser-timeline-zoom"
              type="range"
              min="36"
              max="180"
              step="6"
              value={pixelsPerSecond}
              onChange={(event) => setPixelsPerSecond(Number(event.target.value))}
            />
            <span>{pixelsPerSecond}px/s</span>
          </div>
          <span className="timeline-playhead-readout">{formatFrameTime(playheadFrame, EDITOR_FPS)}</span>
        </div>

        <div className="browser-timeline-frame">
          <div className="browser-track-labels" aria-hidden="true">
            <div className="browser-track-label-spacer" />
            {EDITOR_TRACKS.map((track) => (
              <div className={`browser-track-label lane-label-${track.id}`} key={track.id}>
                <strong>{track.label}</strong>
                <span>{track.description}</span>
              </div>
            ))}
          </div>
          <div className="browser-timeline-scroll">
            <div className="browser-timeline-content" style={{ width: timelineWidthPx }}>
              <TimelineRuler
                widthPx={timelineWidthPx}
                pixelsPerSecond={pixelsPerSecond}
                fps={EDITOR_FPS}
                totalFrames={totalFrames}
                onScrub={handleScrub}
              />
              {EDITOR_TRACKS.map((track) => (
                <TimelineTrack
                  key={track.id}
                  lane={track.id}
                  clips={clips}
                  widthPx={timelineWidthPx}
                  pixelsPerSecond={pixelsPerSecond}
                  fps={EDITOR_FPS}
                  selectedClipIds={selectedClipIds}
                  primaryClipId={selection.primaryClipId}
                  onSelectClip={handleSelectClip}
                  onMoveClip={handleMoveClip}
                  onScrub={handleScrub}
                />
              ))}
              <div className="browser-playhead-line" style={{ left: (playheadFrame / EDITOR_FPS) * pixelsPerSecond }} aria-hidden="true">
                <span />
              </div>
            </div>
          </div>
        </div>
        <p className="browser-timeline-help">Drag selected clips together. Ctrl/Cmd-click toggles clips; Shift-click selects a range on one track. Clips cannot overlap on the same track. Click or drag the ruler to scrub.</p>
      </section>

      <div className="browser-editor-footer">
        <p className="browser-editor-notice" role="status">{mediaError || notice}</p>
        <p className="browser-export-limitation">Local preview only · browser editor export is not connected to the FFmpeg backend yet.</p>
      </div>
    </section>
  );
}
