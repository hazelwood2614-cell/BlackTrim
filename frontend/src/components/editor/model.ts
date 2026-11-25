export const EDITOR_FPS = 30;

export type MediaType = "video" | "image" | "audio";
export type TrackLane = "visual" | "audio";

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
}

export interface TrackDefinition {
  id: TrackLane;
  label: string;
  description: string;
}

export const EDITOR_TRACKS: TrackDefinition[] = [
  { id: "visual", label: "Video / Visual", description: "Video and still images" },
  { id: "audio", label: "Audio / Voiceover", description: "Narration and audio clips" },
];

export function visibleClipFrames(clip: TimelineClip): number {
  return Math.max(1, clip.sourceDurationFrames - clip.trimInFrames - clip.trimOutFrames);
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
  const offset = Math.max(0, Math.min(visibleClipFrames(clip), timelineFrame - clip.timelineStartFrame));
  return clip.sourceStartFrame + clip.trimInFrames + offset;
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
