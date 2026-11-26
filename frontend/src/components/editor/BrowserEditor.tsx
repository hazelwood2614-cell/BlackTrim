import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { ChangeEvent } from "react";
import {
  cancelEditorExport,
  editorExportDownloadUrl,
  getEditorExportJob,
  isRetryableApiError,
  readEditorAssetBlob,
  submitEditorExport,
  uploadEditorAsset,
} from "../../api";
import type {
  EditorExportJobStatusResponse,
  EditorExportRequest,
} from "../../api";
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
  effectiveTrackEnabled,
  formatFrameTime,
  sourceFrameAtTimelineFrame,
  visibleClipFrames,
} from "./model";
import type { ClipPlacement, ClipSelectionModifiers, ClipSelectionState, MediaAsset, MediaType, TimelineClip, TrackDefinition, TrackLane, TrackType } from "./model";
import { TimelineRuler, TimelineTrack } from "./TimelineTrack";

interface BrowserEditorProps {
  isActive: boolean;
}

const STILL_IMAGE_SECONDS = 5;
const EXPORT_RESOLUTIONS = ["1280x720", "1920x1080", "3840x2160"] as const;
const EXPORT_FRAME_RATES = [24, 25, 30, 50, 60] as const;

function detectMediaType(file: File): MediaType | null {
  const extension = file.name.split(".").pop()?.toLowerCase() ?? "";
  if (["mp4", "mov", "webm", "m4v", "mkv", "avi"].includes(extension)) return "video";
  if (["png", "jpg", "jpeg", "webp", "bmp"].includes(extension)) return "image";
  if (["mp3", "wav", "m4a", "aac", "ogg", "flac"].includes(extension)) return "audio";
  return null;
}

function readMediaDurationFrames(url: string, type: MediaType): Promise<number> {
  if (type === "image") return Promise.resolve(STILL_IMAGE_SECONDS * EDITOR_FPS);

  return new Promise((resolve, reject) => {
    const media: HTMLMediaElement = type === "video"
      ? document.createElement("video")
      : document.createElement("audio");
    media.preload = "metadata";
    let finished = false;

    const cleanup = () => {
      window.clearTimeout(timeoutId);
      media.removeEventListener("loadedmetadata", onMetadata);
      media.removeEventListener("error", onError);
      media.removeAttribute("src");
      media.load();
    };
    const finish = (seconds: number) => {
      if (finished) return;
      finished = true;
      cleanup();
      if (!Number.isFinite(seconds) || seconds <= 0) {
        reject(new Error("The browser could not read a valid media duration."));
        return;
      }
      resolve(Math.max(1, Math.round(seconds * EDITOR_FPS)));
    };
    const onMetadata = () => finish(media.duration);
    const onError = () => {
      if (finished) return;
      finished = true;
      cleanup();
      reject(new Error("The browser could not decode this media file's metadata."));
    };
    const timeoutId = window.setTimeout(() => {
      if (finished) return;
      finished = true;
      cleanup();
      reject(new Error("Media metadata was not available within 15 seconds."));
    }, 15_000);

    media.addEventListener("loadedmetadata", onMetadata, { once: true });
    media.addEventListener("error", onError, { once: true });
    media.src = url;
    media.load();
  });
}

function laneForMedia(type: MediaType): TrackType {
  return type === "audio" ? "audio" : "visual";
}

function delayWithSignal(milliseconds: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(new Error("Export status checking was cancelled."));
      return;
    }
    const timeoutId = window.setTimeout(() => {
      signal.removeEventListener("abort", onAbort);
      resolve();
    }, milliseconds);
    const onAbort = () => {
      window.clearTimeout(timeoutId);
      signal.removeEventListener("abort", onAbort);
      reject(new Error("Export status checking was cancelled."));
    };
    signal.addEventListener("abort", onAbort, { once: true });
  });
}

function makeClip(asset: MediaAsset, timelineStartFrame: number, laneId: string): TimelineClip {
  return {
    id: crypto.randomUUID(),
    assetId: asset.id,
    name: asset.name,
    laneId,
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
  const [tracks, setTracks] = useState<TrackDefinition[]>(() => EDITOR_TRACKS.map((track) => ({ ...track })));
  const [selectedTrackId, setSelectedTrackId] = useState("V1");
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
  const [projectId] = useState(() => crypto.randomUUID());
  const [exportPanelOpen, setExportPanelOpen] = useState(false);
  const [exportSubmitting, setExportSubmitting] = useState(false);
  const [uploadProgress, setUploadProgress] = useState({ percent: 0, completed: 0, total: 0, fileName: "" });
  const [editorExportJobId, setEditorExportJobId] = useState<string | null>(null);
  const [editorExportStatus, setEditorExportStatus] = useState<EditorExportJobStatusResponse | null>(null);
  const [editorExportError, setEditorExportError] = useState("");
  const [isCancellingExport, setIsCancellingExport] = useState(false);
  const [exportResolution, setExportResolution] = useState<(typeof EXPORT_RESOLUTIONS)[number]>("1920x1080");
  const [exportFps, setExportFps] = useState<(typeof EXPORT_FRAME_RATES)[number]>(30);
  const [uploadedAssetIds, setUploadedAssetIds] = useState<Record<string, string>>({});
  const ownedUrlsRef = useRef(new Set<string>());
  const mountedRef = useRef(false);
  const exportControllerRef = useRef<AbortController | null>(null);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      exportControllerRef.current?.abort();
      exportControllerRef.current = null;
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
  const displayedTracks = useMemo(() => [...tracks].sort((a, b) => {
    if (a.type !== b.type) return a.type === "visual" ? -1 : 1;
    return b.order - a.order;
  }), [tracks]);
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

    setMediaError("");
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
      let durationFrames: number;
      try {
        durationFrames = await readMediaDurationFrames(sourceUrl, sourceType);
      } catch (error) {
        URL.revokeObjectURL(sourceUrl);
        ownedUrlsRef.current.delete(sourceUrl);
        if (!mountedRef.current) return;
        const message = `${file.name}: ${error instanceof Error ? error.message : String(error)} The file was not added; try a supported MP4, MOV, WebM, image, or audio file.`;
        setMediaError(message);
        setNotice("One or more files could not be imported because their metadata could not be read.");
        continue;
      }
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
    const type = laneForMedia(asset.sourceType);
    const targetTrack = tracks.find((track) => track.id === selectedTrackId && track.type === type)
      ?? tracks.filter((track) => track.type === type).sort((a, b) => a.order - b.order)[0];
    if (!targetTrack) {
      setNotice(`Add a ${type === "visual" ? "video" : "audio"} track before placing this media.`);
      return;
    }
    const laneEnd = clips
      .filter((clip) => clip.laneId === targetTrack.id)
      .reduce((end, clip) => Math.max(end, clipEndFrame(clip)), 0);
    const clip = makeClip(asset, laneEnd, targetTrack.id);
    setClips((current) => [...current, clip]);
    setSelection({ selectedClipIds: [clip.id], primaryClipId: clip.id, anchorClipId: clip.id });
    setSelectedTrackId(targetTrack.id);
    setNotice(`Added ${asset.name} to ${targetTrack.name}.`);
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

  function handleMoveClip(clipId: string, targetTrackId: TrackLane, targetStartFrame: number) {
    const clip = clips.find((item) => item.id === clipId);
    if (!clip) return;
    const sourceTrack = tracks.find((track) => track.id === clip.laneId);
    const targetTrack = tracks.find((track) => track.id === targetTrackId);
    if (!sourceTrack || !targetTrack || laneForMedia(clip.sourceType) !== targetTrack.type) {
      setNotice("Video and image clips belong on the visual track; audio clips belong on the audio track.");
      return;
    }

    const movingIds = selectedClipIds.includes(clipId) ? selectedClipIds : [clipId];
    const trackDelta = targetTrack.order - sourceTrack.order;
    let startFrame = Math.max(0, Math.floor(targetStartFrame));
    const deltaFrames = startFrame - clip.timelineStartFrame;
    let placements: ClipPlacement[] = movingIds.flatMap((id) => {
      const movingClip = clips.find((item) => item.id === id);
      if (!movingClip) return [];
      const movingTrack = tracks.find((track) => track.id === movingClip.laneId);
      if (!movingTrack) return [];
      const destination = movingClip.id === clipId
        ? targetTrack
        : tracks.find((track) => track.type === movingTrack.type && track.order === movingTrack.order + trackDelta);
      if (!destination) return [];
      return [{
        clipId: movingClip.id,
        laneId: destination.id,
        timelineStartFrame: movingClip.timelineStartFrame + deltaFrames,
      }];
    });

    if (placements.length !== movingIds.length) {
      setNotice("The selected group cannot move that far across tracks while preserving its track offsets.");
      return;
    }

    // Snap the entire group to nearby clip edges, the playhead, or frame zero.
    const movingSet = new Set(movingIds);
    const snapPoints = [0, playheadFrame, ...clips
      .filter((candidate) => !movingSet.has(candidate.id))
      .flatMap((candidate) => [candidate.timelineStartFrame, clipEndFrame(candidate)])];
    let bestDelta = 0;
    let bestDistance = 7;
    for (const placement of placements) {
      const duration = visibleClipFrames(clips.find((candidate) => candidate.id === placement.clipId)!);
      for (const edge of [placement.timelineStartFrame, placement.timelineStartFrame + duration]) {
        for (const snapPoint of snapPoints) {
          const difference = snapPoint - edge;
          if (Math.abs(difference) < bestDistance) {
            bestDistance = Math.abs(difference);
            bestDelta = difference;
          }
        }
      }
    }
    if (bestDelta) {
      placements = placements.map((placement) => ({ ...placement, timelineStartFrame: placement.timelineStartFrame + bestDelta }));
      startFrame += bestDelta;
    }

    if (placements.some((placement) => {
      const movingClip = clips.find((item) => item.id === placement.clipId);
      const destination = tracks.find((track) => track.id === placement.laneId);
      return !movingClip || !destination || laneForMedia(movingClip.sourceType) !== destination.type;
    }) || !canPlaceGroup(clips, placements)) {
      setNotice("That move crosses frame zero or overlaps a clip on one of the destination tracks.");
      return;
    }
    const placementById = new Map(placements.map((placement) => [placement.clipId, placement]));
    setClips((current) => current.map((item) => {
      const placement = placementById.get(item.id);
      return placement ? { ...item, laneId: placement.laneId, timelineStartFrame: placement.timelineStartFrame } : item;
    }));
    setSelectedTrackId(targetTrack.id);
    setNotice(movingIds.length > 1
      ? `Moved ${movingIds.length} clips together to ${formatFrameTime(startFrame)} on ${targetTrack.name}.`
      : `Moved ${clip.name} to ${targetTrack.name} at ${formatFrameTime(startFrame)}.`);
  }

  function handleAddTrack(type: TrackType) {
    if (tracks.length >= 32) {
      setNotice("This project has reached the 32-track export limit.");
      return;
    }
    const sameType = tracks.filter((track) => track.type === type);
    const nextSuffix = Math.max(0, ...sameType.map((track) => Number(track.id.slice(1)) || 0)) + 1;
    const nextOrder = Math.max(-1, ...sameType.map((track) => track.order)) + 1;
    const id = `${type === "visual" ? "V" : "A"}${nextSuffix}`;
    const track: TrackDefinition = {
      id,
      type,
      name: id,
      order: nextOrder,
      muted: false,
      solo: false,
      description: type === "visual" ? "Video and still images" : "Narration and audio clips",
    };
    setTracks((current) => [...current, track]);
    setSelectedTrackId(id);
    setNotice(`Added ${id}. It is now the selected target track.`);
  }

  function handleRenameTrack(trackId: string, name: string) {
    setTracks((current) => current.map((track) => track.id === trackId ? { ...track, name } : track));
  }

  function handleToggleTrack(trackId: string, property: "muted" | "solo") {
    setTracks((current) => current.map((track) => track.id === trackId ? { ...track, [property]: !track[property] } : track));
  }

  function handleDeleteTrack(track: TrackDefinition) {
    if (tracks.filter((candidate) => candidate.type === track.type).length <= 1) {
      setNotice(`Keep at least one ${track.type === "visual" ? "video" : "audio"} track in the timeline.`);
      return;
    }
    if (clips.some((clip) => clip.laneId === track.id)) {
      setNotice(`${track.name} still contains clips. Move or delete them before removing the track.`);
      return;
    }
    const remaining = tracks.filter((candidate) => candidate.id !== track.id);
    setTracks(remaining);
    if (selectedTrackId === track.id) setSelectedTrackId(remaining.find((candidate) => candidate.type === track.type)?.id ?? remaining[0].id);
    setNotice(`Removed empty track ${track.name}.`);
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

  async function waitForEditorExport(jobId: string, signal: AbortSignal) {
    let failures = 0;
    while (!signal.aborted) {
      let status: EditorExportJobStatusResponse;
      try {
        status = await getEditorExportJob(jobId, signal);
        failures = 0;
        if (mountedRef.current) {
          setEditorExportStatus(status);
          setEditorExportError("");
        }
      } catch (error) {
        if (signal.aborted) throw error;
        failures += 1;
        const message = error instanceof Error ? error.message : String(error);
        if (!isRetryableApiError(error) || failures >= 6) {
          throw new Error(`${message} The render may still be running. Use Retry status to resume checking this job; do not start another export.`);
        }
        if (mountedRef.current) {
          setEditorExportError(`Export status is temporarily unavailable (${failures}/6). Retrying automatically… ${message}`);
        }
        await delayWithSignal(Math.min(10_000, 1000 * 2 ** (failures - 1)), signal);
        continue;
      }

      if (["completed", "failed", "cancelled"].includes(status.status)) return;
      await delayWithSignal(900, signal);
    }
  }

  async function handleStartExport() {
    if (exportSubmitting) return;
    if (!clips.length) {
      setEditorExportError("Add at least one timeline clip before exporting.");
      return;
    }
    const hasVisibleVideo = clips.some((clip) => {
      const track = tracks.find((candidate) => candidate.id === clip.laneId);
      return track?.type === "visual" && effectiveTrackEnabled(track, tracks);
    });
    if (!hasVisibleVideo) {
      setEditorExportError("At least one video clip must be on an enabled video track. Unmute a video track or clear video solo before exporting.");
      return;
    }

    const controller = new AbortController();
    exportControllerRef.current?.abort();
    exportControllerRef.current = controller;
    let submittedJobId: string | null = null;
    setExportSubmitting(true);
    setEditorExportError("");
    setEditorExportStatus(null);
    setEditorExportJobId(null);
    try {
      const assetById = new Map(assets.map((asset) => [asset.id, asset]));
      const requiredAssetIds = [...new Set(clips.map((clip) => clip.assetId))];
      const idsForExport: Record<string, string> = { ...uploadedAssetIds };
      setUploadProgress({ percent: 0, completed: 0, total: requiredAssetIds.length, fileName: "" });

      for (let index = 0; index < requiredAssetIds.length; index += 1) {
        const assetId = requiredAssetIds[index];
        if (idsForExport[assetId]) {
          setUploadProgress({
            percent: ((index + 1) / requiredAssetIds.length) * 100,
            completed: index + 1,
            total: requiredAssetIds.length,
            fileName: assetById.get(assetId)?.name ?? "",
          });
          continue;
        }
        const asset = assetById.get(assetId);
        if (!asset) throw new Error("A timeline clip is missing its source media. Re-import the file and try again.");
        setUploadProgress((current) => ({ ...current, fileName: asset.name }));
        const blob = await readEditorAssetBlob(asset.sourceUrl, controller.signal);
        const uploaded = await uploadEditorAsset(blob, asset.name, (filePercent) => {
          setUploadProgress({
            percent: ((index + filePercent / 100) / requiredAssetIds.length) * 100,
            completed: index,
            total: requiredAssetIds.length,
            fileName: asset.name,
          });
        }, controller.signal);
        idsForExport[assetId] = uploaded.asset_id;
        setUploadedAssetIds((current) => ({ ...current, [assetId]: uploaded.asset_id }));
        setUploadProgress({
          percent: ((index + 1) / requiredAssetIds.length) * 100,
          completed: index + 1,
          total: requiredAssetIds.length,
          fileName: asset.name,
        });
      }

      const payload: EditorExportRequest = {
        project_id: projectId,
        timeline_fps: EDITOR_FPS,
        settings: {
          resolution: exportResolution,
          fps: exportFps,
          format: "mp4",
          video_codec: "libx264",
          audio_codec: "aac",
          crf: 23,
        },
        tracks: tracks.map((track) => ({
          track_id: track.id,
          lane: track.type,
          track_type: track.type,
          order: track.order,
          muted: track.muted,
          solo: track.solo,
          enabled: effectiveTrackEnabled(track, tracks),
          clips: clips.filter((clip) => clip.laneId === track.id).map((clip) => ({
            clip_id: clip.id,
            asset_id: idsForExport[clip.assetId],
            start_frame: clip.timelineStartFrame,
            duration_frames: visibleClipFrames(clip),
            source_start_frame: clip.sourceStartFrame,
            source_duration_frames: clip.sourceDurationFrames,
            trim_in_frames: clip.trimInFrames,
            trim_out_frames: clip.trimOutFrames,
            speed: clip.speed,
            gain: clip.gain,
            pan: clip.pan,
            fade_in_frames: clip.fadeInFrames,
            fade_out_frames: clip.fadeOutFrames,
          })),
        })),
      };

      const accepted = await submitEditorExport(payload, controller.signal);
      submittedJobId = accepted.job_id;
      setEditorExportJobId(accepted.job_id);
      setEditorExportStatus({
        job_id: accepted.job_id,
        status: "queued",
        progress_percentage: 0,
        current_step: "Queued for FFmpeg rendering",
        error_message: null,
        result: null,
      });

      await waitForEditorExport(accepted.job_id, controller.signal);
    } catch (error) {
      if (mountedRef.current) {
        setEditorExportError(controller.signal.aborted
          ? (submittedJobId ? "Status checking stopped. The server render may continue; use Retry status to reconnect or Cancel render to stop it." : "Export preparation was cancelled. No render job was submitted.")
          : error instanceof Error ? error.message : String(error));
      }
    } finally {
      if (exportControllerRef.current === controller) exportControllerRef.current = null;
      if (mountedRef.current) setExportSubmitting(false);
    }
  }

  async function handleRetryExportStatus() {
    if (!editorExportJobId || exportSubmitting) return;
    const controller = new AbortController();
    exportControllerRef.current?.abort();
    exportControllerRef.current = controller;
    setExportSubmitting(true);
    setEditorExportError("");
    try {
      await waitForEditorExport(editorExportJobId, controller.signal);
    } catch (error) {
      if (mountedRef.current) setEditorExportError(error instanceof Error ? error.message : String(error));
    } finally {
      if (exportControllerRef.current === controller) exportControllerRef.current = null;
      if (mountedRef.current) setExportSubmitting(false);
    }
  }

  function handleCancelExportPreparation() {
    exportControllerRef.current?.abort();
  }

  async function handleCancelExport() {
    if (!editorExportJobId || isCancellingExport) return;
    setIsCancellingExport(true);
    try {
      const status = await cancelEditorExport(editorExportJobId);
      setEditorExportStatus(status);
    } catch (error) {
      setEditorExportError(error instanceof Error ? error.message : String(error));
    } finally {
      setIsCancellingExport(false);
    }
  }

  return (
    <section className="browser-editor-shell" aria-labelledby="browser-editor-title">
      <div className="browser-editor-header">
        <div>
          <p className="eyebrow">LOCAL BROWSER WORKSPACE · PHASE 3 EXPORT</p>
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
                accept=".mp4,.mov,.webm,.mkv,.m4v,.avi,.png,.jpg,.jpeg,.webp,.bmp,.mp3,.wav,.m4a,.aac,.ogg,.flac"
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
          <p className="browser-media-note">Files stay in this browser until export; required clips upload to the render service when you start one.</p>
        </section>

        <PreviewPlayer
          clips={clips}
          tracks={tracks}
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
          <div className="timeline-track-actions">
            <button type="button" className="editor-button editor-button-subtle" onClick={() => handleAddTrack("visual")}>＋ Video track</button>
            <button type="button" className="editor-button editor-button-subtle" onClick={() => handleAddTrack("audio")}>＋ Audio track</button>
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
          <button type="button" className="editor-button editor-button-primary editor-export-trigger" onClick={() => setExportPanelOpen(true)}>
            Export video
          </button>
        </div>

        <div className="browser-timeline-frame">
          <div
            className="browser-track-labels"
            style={{ gridTemplateRows: `30px repeat(${displayedTracks.length}, 64px)` }}
          >
            <div className="browser-track-label-spacer">TRACKS</div>
            {displayedTracks.map((track) => (
              <div className={`browser-track-label lane-label-${track.type}${selectedTrackId === track.id ? " is-target-track" : ""}`} key={track.id}>
                <div className="browser-track-label-heading">
                  <input
                    className="browser-track-name-input"
                    aria-label={`Rename ${track.name}`}
                    value={track.name}
                    maxLength={24}
                    onChange={(event) => handleRenameTrack(track.id, event.target.value)}
                    onBlur={() => { if (!track.name.trim()) handleRenameTrack(track.id, track.id); }}
                  />
                  <button
                    type="button"
                    className={`track-target-button${selectedTrackId === track.id ? " is-active" : ""}`}
                    aria-pressed={selectedTrackId === track.id}
                    onClick={() => setSelectedTrackId(track.id)}
                  >Target</button>
                </div>
                <div className="browser-track-label-actions">
                  <button type="button" className={track.muted ? "is-active" : ""} aria-label={`Mute track ${track.name}`} aria-pressed={track.muted} title={`Mute ${track.name}`} onClick={() => handleToggleTrack(track.id, "muted")}>M</button>
                  <button type="button" className={track.solo ? "is-active" : ""} aria-label={`Solo track ${track.name}`} aria-pressed={track.solo} title={`Solo ${track.name}`} onClick={() => handleToggleTrack(track.id, "solo")}>S</button>
                  <button type="button" className="track-delete-button" title={`Delete empty ${track.name}`} aria-label={`Delete track ${track.name}`} onClick={() => handleDeleteTrack(track)}>×</button>
                  <span className="browser-track-description">{track.description}</span>
                </div>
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
              {displayedTracks.map((track) => (
                <TimelineTrack
                  key={track.id}
                  trackId={track.id}
                  trackType={track.type}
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
        <p className="browser-export-note">Local media uploads to the render workspace only when you start an export.</p>
      </div>

      {exportPanelOpen && (
        <div className="editor-export-backdrop" onMouseDown={(event) => {
          if (event.target === event.currentTarget) setExportPanelOpen(false);
        }}>
          <section className="editor-export-dialog" role="dialog" aria-modal="true" aria-labelledby="editor-export-title">
            <div className="editor-export-dialog-heading">
              <div>
                <span className="editor-panel-kicker">SERVER RENDER</span>
                <h3 id="editor-export-title">Export video</h3>
              </div>
              <button type="button" className="editor-icon-button" onClick={() => setExportPanelOpen(false)} aria-label="Close export panel">×</button>
            </div>
            <p className="editor-export-intro">BlackTrim uploads the timeline media and renders an MP4 on the server with FFmpeg.</p>

            <div className="editor-export-settings">
              <label className="editor-number-field">
                <span>Resolution</span>
                <select value={exportResolution} onChange={(event) => setExportResolution(event.target.value as (typeof EXPORT_RESOLUTIONS)[number])} disabled={exportSubmitting}>
                  {EXPORT_RESOLUTIONS.map((resolution) => <option key={resolution} value={resolution}>{resolution}</option>)}
                </select>
              </label>
              <label className="editor-number-field">
                <span>Frame rate</span>
                <select value={exportFps} onChange={(event) => setExportFps(Number(event.target.value) as (typeof EXPORT_FRAME_RATES)[number])} disabled={exportSubmitting}>
                  {EXPORT_FRAME_RATES.map((fps) => <option key={fps} value={fps}>{fps} fps</option>)}
                </select>
              </label>
            </div>

            {uploadProgress.total > 0 && exportSubmitting && !editorExportJobId && (
              <div className="editor-export-progress">
                <div className="editor-export-progress-heading">
                  <strong>Uploading media</strong>
                  <span>{uploadProgress.completed}/{uploadProgress.total} files · {Math.round(uploadProgress.percent)}%</span>
                </div>
                <progress max="100" value={uploadProgress.percent} aria-label="Media upload progress" />
                {uploadProgress.fileName && <small>{uploadProgress.fileName}</small>}
              </div>
            )}

            {editorExportStatus && (
              <div className="editor-export-progress" aria-live="polite">
                <div className="editor-export-progress-heading">
                  <strong>{editorExportStatus.status === "completed" ? "Render complete" : editorExportStatus.status === "failed" ? "Render failed" : editorExportStatus.status === "cancelled" ? "Render cancelled" : "Rendering video"}</strong>
                  <span>{Math.round(editorExportStatus.progress_percentage)}%</span>
                </div>
                <progress max="100" value={editorExportStatus.progress_percentage} aria-label="FFmpeg render progress" />
                <small>{editorExportStatus.current_step}</small>
              </div>
            )}

            {(editorExportError || editorExportStatus?.error_message) && (
              <div className="editor-export-error" role="alert">{editorExportError || editorExportStatus?.error_message}</div>
            )}

            {editorExportJobId && editorExportError && editorExportStatus && ["queued", "processing"].includes(editorExportStatus.status) && !exportSubmitting && (
              <button type="button" className="editor-button editor-button-subtle" onClick={() => void handleRetryExportStatus()}>
                Retry status check
              </button>
            )}

            {editorExportStatus?.status === "completed" && editorExportStatus.result && editorExportJobId && (
              <div className="editor-export-complete">
                <p>{editorExportStatus.result.resolution} at {editorExportStatus.result.fps} fps · {(editorExportStatus.result.total_duration_ms / 1000).toFixed(2)} seconds</p>
                <a className="editor-button editor-button-primary" href={editorExportDownloadUrl(editorExportJobId)}>Download MP4</a>
              </div>
            )}

            <div className="editor-export-actions">
              <button type="button" className="editor-button editor-button-subtle" onClick={() => setExportPanelOpen(false)}>
                Close
              </button>
              {editorExportJobId && editorExportStatus && ["queued", "processing"].includes(editorExportStatus.status) ? (
                <button type="button" className="editor-button editor-button-danger" onClick={() => void handleCancelExport()} disabled={isCancellingExport}>
                  {isCancellingExport ? "Cancelling…" : "Cancel render"}
                </button>
              ) : exportSubmitting && !editorExportJobId ? (
                <button type="button" className="editor-button editor-button-danger" onClick={handleCancelExportPreparation}>
                  Cancel upload / setup
                </button>
              ) : (
                <button type="button" className="editor-button editor-button-primary" onClick={() => void handleStartExport()} disabled={exportSubmitting || !clips.length}>
                  {exportSubmitting ? "Preparing export…" : "Start MP4 export"}
                </button>
              )}
            </div>
          </section>
        </div>
      )}
    </section>
  );
}
