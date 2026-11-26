export const EDITOR_FPS = 30;

export type MediaType = "video" | "image" | "audio";
export type TrackType = "visual" | "audio";
/** The name is retained for component compatibility; clips now point at a concrete track ID. */
export type TrackLane = string;

export interface MediaAsset {
  id: string;
  name: string;
  sourceUrl: string;
  sourceType: MediaType;
  durationFrames: number;
  fileSizeBytes: number;
}

export interface TimelineClip {
  id: string;
  assetId: string;
  name: string;
  laneId: TrackLane;
  sourceUrl: string;
  sourceType: MediaType;
  timelineStartFrame: number;
  sourceStartFrame: number;
  sourceDurationFrames: number;
  trimInFrames: number;
  trimOutFrames: number;
  gain: number;
  pan: number;
  fadeInFrames: number;
  fadeOutFrames: number;
  speed: number;
}

export interface ClipSelectionState {
  selectedClipIds: string[];
  primaryClipId: string | null;
  anchorClipId: string | null;
}

export interface ClipSelectionModifiers {
  toggle: boolean;
  extend: boolean;
  laneClipIds: string[];
}

export interface ClipPlacement {
  clipId: string;
  laneId: TrackLane;
  timelineStartFrame: number;
}

export interface TrackDefinition {
  id: string;
  type: TrackType;
  name: string;
  order: number;
  muted: boolean;
  solo: boolean;
  description: string;
}

export const EDITOR_TRACKS: TrackDefinition[] = [
  { id: "V1", type: "visual", name: "V1", order: 0, muted: false, solo: false, description: "Video and still images" },
  { id: "A1", type: "audio", name: "A1", order: 0, muted: false, solo: false, description: "Narration and audio clips" },
];

export function effectiveTrackEnabled(track: TrackDefinition, tracks: TrackDefinition[]): boolean {
  if (track.muted) return false;
  const sameType = tracks.filter((candidate) => candidate.type === track.type);
  return !sameType.some((candidate) => candidate.solo && !candidate.muted) || track.solo;
}

export function activeClipsAtFrame(
  clips: TimelineClip[],
  tracks: TrackDefinition[],
  type: TrackType,
  frame: number
): TimelineClip[] {
  const trackById = new Map(tracks.map((track) => [track.id, track]));
  return clips
    .filter((clip) => {
      const track = trackById.get(clip.laneId);
      return track?.type === type && effectiveTrackEnabled(track, tracks)
        && frame >= clip.timelineStartFrame && frame < clipEndFrame(clip);
    })
    .sort((a, b) => (trackById.get(a.laneId)?.order ?? 0) - (trackById.get(b.laneId)?.order ?? 0)
      || a.timelineStartFrame - b.timelineStartFrame);
}

export function visibleClipFrames(clip: TimelineClip): number {
  const speed = Number.isFinite(clip.speed) && clip.speed > 0 ? clip.speed : 1;
  const sourceFrames = Math.max(1, clip.sourceDurationFrames - clip.trimInFrames - clip.trimOutFrames);
  return Math.max(1, Math.round(sourceFrames / speed));
}

export function clipEndFrame(clip: TimelineClip): number {
  return clip.timelineStartFrame + visibleClipFrames(clip);
}

export function activeClipAtFrame(
  clips: TimelineClip[],
  lane: TrackLane,
  frame: number
): TimelineClip | null {
  return clips
    .filter((clip) => clip.laneId === lane && frame >= clip.timelineStartFrame && frame < clipEndFrame(clip))
    .sort((a, b) => b.timelineStartFrame - a.timelineStartFrame)[0] ?? null;
}

export function sourceFrameAtTimelineFrame(clip: TimelineClip, timelineFrame: number): number {
  const timelineOffset = Math.max(0, Math.min(visibleClipFrames(clip) - 1, timelineFrame - clip.timelineStartFrame));
  const sourceOffset = Math.round(timelineOffset * (clip.speed > 0 ? clip.speed : 1));
  const sourceEndOffset = Math.max(clip.trimInFrames, clip.sourceDurationFrames - clip.trimOutFrames - 1);
  return clip.sourceStartFrame + Math.min(sourceEndOffset, clip.trimInFrames + sourceOffset);
}

export function timelineFrameAtSourceFrame(clip: TimelineClip, sourceFrame: number): number {
  const speed = clip.speed > 0 ? clip.speed : 1;
  const sourceOffset = sourceFrame - clip.sourceStartFrame - clip.trimInFrames;
  return clip.timelineStartFrame + Math.round(sourceOffset / speed);
}

export function clipFadeEnvelope(clip: TimelineClip, timelineFrame: number): number {
  const position = Math.max(0, Math.min(visibleClipFrames(clip), timelineFrame - clip.timelineStartFrame));
  const duration = visibleClipFrames(clip);
  const fadeIn = clip.fadeInFrames > 0 ? Math.min(1, position / clip.fadeInFrames) : 1;
  const remaining = Math.max(0, duration - position);
  const fadeOut = clip.fadeOutFrames > 0 ? Math.min(1, remaining / clip.fadeOutFrames) : 1;
  return Math.max(0, Math.min(1, fadeIn, fadeOut));
}

export function framesFromSeconds(seconds: number, fps = EDITOR_FPS): number {
  if (!Number.isFinite(seconds)) return 0;
  return Math.max(0, Math.round(seconds * fps));
}

export function formatFrameTime(frame: number, fps = EDITOR_FPS): string {
  const safeFrame = Math.max(0, Math.floor(frame));
  const totalSeconds = Math.floor(safeFrame / fps);
  const frames = safeFrame % fps;
  const minutes = Math.floor(totalSeconds / 60);
  const seconds = totalSeconds % 60;
  return `${String(minutes).padStart(2, "0")}:${String(seconds).padStart(2, "0")}:${String(frames).padStart(2, "0")}`;
}

export function canPlaceClip(
  clips: TimelineClip[],
  clipId: string,
  lane: TrackLane,
  startFrame: number,
  durationFrames: number
): boolean {
  const endFrame = startFrame + durationFrames;
  return !clips.some((other) => {
    if (other.id === clipId || other.laneId !== lane) return false;
    return startFrame < clipEndFrame(other) && endFrame > other.timelineStartFrame;
  });
}

export function canPlaceGroup(clips: TimelineClip[], placements: ClipPlacement[]): boolean {
  const movingIds = new Set(placements.map((placement) => placement.clipId));
  if (movingIds.size !== placements.length) return false;
  const moving = placements.flatMap((placement) => {
    const clip = clips.find((candidate) => candidate.id === placement.clipId);
    return clip ? [{ clip, placement, duration: visibleClipFrames(clip) }] : [];
  });
  if (moving.length !== placements.length) return false;

  for (let index = 0; index < moving.length; index += 1) {
    const current = moving[index];
    const currentEnd = current.placement.timelineStartFrame + current.duration;
    if (current.placement.timelineStartFrame < 0) return false;

    for (const existing of clips) {
      if (movingIds.has(existing.id) || existing.laneId !== current.placement.laneId) continue;
      if (current.placement.timelineStartFrame < clipEndFrame(existing) && currentEnd > existing.timelineStartFrame) return false;
    }

    for (let otherIndex = index + 1; otherIndex < moving.length; otherIndex += 1) {
      const other = moving[otherIndex];
      if (other.placement.laneId !== current.placement.laneId) continue;
      const otherEnd = other.placement.timelineStartFrame + other.duration;
      if (current.placement.timelineStartFrame < otherEnd && currentEnd > other.placement.timelineStartFrame) return false;
    }
  }

  return true;
}
