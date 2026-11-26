import { useEffect, useRef } from "react";
import {
  activeClipsAtFrame,
  clipFadeEnvelope,
  clipEndFrame,
  formatFrameTime,
  sourceFrameAtTimelineFrame,
  timelineFrameAtSourceFrame,
} from "./model";
import type { TimelineClip, TrackDefinition } from "./model";

interface PreviewPlayerProps {
  clips: TimelineClip[];
  tracks: TrackDefinition[];
  playheadFrame: number;
  totalFrames: number;
  fps: number;
  isPlaying: boolean;
  onPlayheadChange: (frame: number) => void;
  onScrub: (frame: number) => void;
  onTogglePlayback: () => void;
  onPlaybackEnd: () => void;
  onPlaybackIssue: (message: string) => void;
}

interface MediaAudioGraph {
  gain: GainNode;
  panner: StereoPannerNode | null;
}

function seekToFrame(media: HTMLMediaElement | undefined, clip: TimelineClip, timelineFrame: number, fps: number) {
  if (!media || media.readyState < HTMLMediaElement.HAVE_METADATA) return;
  const target = sourceFrameAtTimelineFrame(clip, timelineFrame) / fps;
  if (Math.abs(media.currentTime - target) > 0.025) {
    try {
      media.currentTime = target;
    } catch {
      // A few browsers reject seeking until a decoded frame is available.
    }
  }
}

export function PreviewPlayer({
  clips,
  tracks,
  playheadFrame,
  totalFrames,
  fps,
  isPlaying,
  onPlayheadChange,
  onScrub,
  onTogglePlayback,
  onPlaybackEnd,
  onPlaybackIssue,
}: PreviewPlayerProps) {
  const mediaElementsRef = useRef(new Map<string, HTMLMediaElement>());
  const mediaRefCallbacksRef = useRef(new Map<string, (media: HTMLMediaElement | null) => void>());
  const audioContextRef = useRef<AudioContext | null>(null);
  const audioGraphsRef = useRef(new WeakMap<HTMLMediaElement, MediaAudioGraph>());
  const fallbackReportedRef = useRef(false);
  const mountedRef = useRef(false);
  const visualClips = activeClipsAtFrame(clips, tracks, "visual", playheadFrame);
  const audioClips = activeClipsAtFrame(clips, tracks, "audio", playheadFrame);
  const audioSoloActive = tracks.some((track) => track.type === "audio" && track.solo && !track.muted);
  const videoAudioClips = audioSoloActive ? [] : visualClips.filter((clip) => clip.sourceType === "video");
  const mediaClips = [...visualClips.filter((clip) => clip.sourceType === "video"), ...audioClips];
  const mediaClipIds = mediaClips.map((clip) => clip.id).join("|");
  const trackById = new Map(tracks.map((track) => [track.id, track]));

  function getMediaRef(clipId: string) {
    let callback = mediaRefCallbacksRef.current.get(clipId);
    if (!callback) {
      callback = (media) => {
        if (media) mediaElementsRef.current.set(clipId, media);
        else {
          mediaElementsRef.current.delete(clipId);
          mediaRefCallbacksRef.current.delete(clipId);
        }
      };
      mediaRefCallbacksRef.current.set(clipId, callback);
    }
    return callback;
  }

  function reportFallback(message: string) {
    if (fallbackReportedRef.current) return;
    fallbackReportedRef.current = true;
    onPlaybackIssue(message);
  }

  function getMediaAudioGraph(media: HTMLMediaElement): MediaAudioGraph | null {
    const cached = audioGraphsRef.current.get(media);
    if (cached) return cached;
    if (typeof window.AudioContext !== "function") return null;

    try {
      const context = audioContextRef.current ?? new window.AudioContext();
      audioContextRef.current = context;
      const source = context.createMediaElementSource(media);
      const gain = context.createGain();
      let panner: StereoPannerNode | null = null;
      source.connect(gain);
      if (typeof context.createStereoPanner === "function") {
        try {
          panner = context.createStereoPanner();
          gain.connect(panner);
          panner.connect(context.destination);
        } catch {
          panner = null;
          gain.connect(context.destination);
          reportFallback("Stereo panning is unavailable; gain and fades remain active.");
        }
      } else {
        gain.connect(context.destination);
        reportFallback("Stereo panning is unavailable; gain and fades remain active.");
      }
      const graph = { gain, panner };
      audioGraphsRef.current.set(media, graph);
      return graph;
    } catch {
      reportFallback("Web Audio controls are unavailable in this browser; native volume is being used where possible.");
      return null;
    }
  }

  function applyMediaControls(media: HTMLMediaElement | undefined, clip: TimelineClip, frame: number) {
    if (!media) return;
    media.playbackRate = Math.max(0.5, Math.min(2, clip.speed || 1));
    if ("preservesPitch" in media) media.preservesPitch = true;
    const effectiveGain = Math.max(0, Math.min(4, clip.gain)) * clipFadeEnvelope(clip, frame);
    const effectivePan = Math.max(-1, Math.min(1, clip.pan));
    const graph = getMediaAudioGraph(media);
    const context = audioContextRef.current;
    if (graph && context) {
      graph.gain.gain.setTargetAtTime(effectiveGain, context.currentTime, 0.015);
      if (graph.panner) graph.panner.pan.setTargetAtTime(effectivePan, context.currentTime, 0.015);
      else if (effectivePan !== 0) reportFallback("Stereo panning is not supported by this browser; gain and fades remain active.");
    } else {
      media.volume = Math.max(0, Math.min(1, effectiveGain));
      if (effectivePan !== 0 || effectiveGain > 1) reportFallback("Stereo panning and gain above 100% require Web Audio support; native volume is being used.");
    }
  }

  function playElement(media: HTMLMediaElement | undefined) {
    if (!media) return;
    void media.play().catch(() => onPlaybackIssue("The browser could not start media playback. Press Play to try again."));
  }

  function handleMediaReady(clip: TimelineClip) {
    const media = mediaElementsRef.current.get(clip.id);
    seekToFrame(media, clip, playheadFrame, fps);
    applyMediaControls(media, clip, playheadFrame);
    if (isPlaying) playElement(media);
  }

  function handlePlaybackToggle() {
    if (isPlaying) {
      onPlaybackEnd();
      return;
    }
    for (const clip of mediaClips) {
      const media = mediaElementsRef.current.get(clip.id);
      if (media) getMediaAudioGraph(media);
    }
    const context = audioContextRef.current;
    if (context?.state === "suspended") {
      void context.resume().catch(() => reportFallback("The browser blocked enhanced audio controls; native volume will be used."));
    }
    onTogglePlayback();
  }

  useEffect(() => {
    const activeIds = new Set(mediaClips.map((clip) => clip.id));
    for (const [clipId, media] of mediaElementsRef.current) {
      if (!activeIds.has(clipId)) media.pause();
    }

    for (const clip of mediaClips) {
      const media = mediaElementsRef.current.get(clip.id);
      if (!media) continue;
      applyMediaControls(media, clip, playheadFrame);
      if (isPlaying) playElement(media);
      else {
        seekToFrame(media, clip, playheadFrame, fps);
        media.pause();
      }
    }
  }, [mediaClipIds, isPlaying, fps, clips]);

  useEffect(() => {
    if (isPlaying) return;
    for (const clip of mediaClips) {
      const media = mediaElementsRef.current.get(clip.id);
      seekToFrame(media, clip, playheadFrame, fps);
      applyMediaControls(media, clip, playheadFrame);
    }
  }, [playheadFrame, mediaClipIds, isPlaying, fps, clips]);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      const context = audioContextRef.current;
      window.setTimeout(() => {
        if (mountedRef.current || audioContextRef.current !== context) return;
        audioContextRef.current = null;
        if (context && context.state !== "closed") void context.close().catch(() => undefined);
      }, 0);
    };
  }, []);

  useEffect(() => {
    if (!isPlaying) return;
    const startTime = performance.now();
    const startFrame = playheadFrame;
    let lastFrame = startFrame;
    let animationId = 0;
    const referenceClip = mediaClips[0];

    const tick = (now: number) => {
      const referenceMedia = referenceClip ? mediaElementsRef.current.get(referenceClip.id) : undefined;
      let nextFrame: number;
      if (referenceMedia && referenceClip && referenceMedia.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA
          && !referenceMedia.paused && !referenceMedia.ended) {
        nextFrame = timelineFrameAtSourceFrame(referenceClip, Math.round(referenceMedia.currentTime * fps));
        nextFrame = Math.max(referenceClip.timelineStartFrame, Math.min(clipEndFrame(referenceClip) - 1, nextFrame));
      } else {
        nextFrame = startFrame + ((now - startTime) / 1000) * fps;
      }

      for (const clip of mediaClips) {
        const media = mediaElementsRef.current.get(clip.id);
        if (!media) continue;
        applyMediaControls(media, clip, nextFrame);
        if (clip.id !== referenceClip?.id) {
          const targetSeconds = sourceFrameAtTimelineFrame(clip, nextFrame) / fps;
          if (Math.abs(media.currentTime - targetSeconds) > 0.12) {
            try { media.currentTime = targetSeconds; } catch { /* Wait for the next sync tick. */ }
          }
        }
      }

      if (nextFrame >= totalFrames) {
        onPlayheadChange(totalFrames);
        onPlaybackEnd();
        return;
      }
      const roundedFrame = Math.max(0, Math.floor(nextFrame));
      if (roundedFrame !== Math.floor(lastFrame)) onPlayheadChange(roundedFrame);
      lastFrame = nextFrame;
      animationId = requestAnimationFrame(tick);
    };

    animationId = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(animationId);
  }, [isPlaying, mediaClipIds, fps, totalFrames, onPlayheadChange, onPlaybackEnd, clips, tracks]);

  const visualLabel = visualClips.length ? `Preview with ${visualClips.length} active visual layer${visualClips.length === 1 ? "" : "s"}` : "No active visual layer";

  return (
    <section className="browser-preview-panel" aria-label="Preview monitor">
      <div className="editor-panel-heading preview-panel-heading">
        <div>
          <span className="editor-panel-kicker">MONITOR</span>
          <h3>Preview</h3>
        </div>
        <span className="preview-frame-rate">{fps} fps</span>
      </div>

      <div className="browser-preview-stage" aria-label={visualLabel}>
        {visualClips.map((clip) => {
          const order = trackById.get(clip.laneId)?.order ?? 0;
          return clip.sourceType === "video" ? (
            <video
              key={clip.id}
              ref={getMediaRef(clip.id)}
              src={clip.sourceUrl}
              playsInline
              preload="auto"
              muted={audioSoloActive}
              aria-label={`Video preview layer: ${clip.name}`}
              style={{ position: "absolute", inset: 0, zIndex: order + 1 }}
              onLoadedMetadata={() => handleMediaReady(clip)}
              onError={() => onPlaybackIssue(`Could not preview ${clip.name}.`)}
            />
          ) : (
            <img
              key={clip.id}
              src={clip.sourceUrl}
              alt={`Preview layer: ${clip.name}`}
              style={{ position: "absolute", inset: 0, zIndex: order + 1 }}
            />
          );
        })}
        {!visualClips.length && (
          <div className="preview-stage-empty">
            <span className="preview-empty-glyph" aria-hidden="true">◫</span>
            <strong>{audioClips.length || videoAudioClips.length ? "Audio preview" : "No visual at this position"}</strong>
            <span>{audioClips[0]?.name ?? videoAudioClips[0]?.name ?? "Add a video or image to an active visual track."}</span>
          </div>
        )}
        {audioClips.map((clip) => (
          <audio
            key={clip.id}
            ref={getMediaRef(clip.id)}
            className="browser-preview-audio"
            src={clip.sourceUrl}
            preload="auto"
            aria-hidden="true"
            onLoadedMetadata={() => handleMediaReady(clip)}
            onError={() => onPlaybackIssue(`Could not play ${clip.name}.`)}
          />
        ))}
        {/* Video elements carry their own source audio; separate audio elements mix concurrently. */}
        <span className="preview-timecode">{formatFrameTime(playheadFrame, fps)}</span>
      </div>

      <div className="browser-transport">
        <button
          type="button"
          className="editor-button editor-button-primary transport-play-button"
          onClick={handlePlaybackToggle}
          aria-label={isPlaying ? "Pause playback" : "Play preview"}
        >
          {isPlaying ? "Pause" : "Play"}
        </button>
        <span className="transport-time-readout">
          {formatFrameTime(playheadFrame, fps)} <span>/</span> {formatFrameTime(totalFrames, fps)}
        </span>
        <input
          className="transport-scrubber"
          type="range"
          min="0"
          max={Math.max(1, totalFrames)}
          step="1"
          value={Math.min(playheadFrame, totalFrames)}
          onPointerDown={() => { if (isPlaying) onPlaybackEnd(); }}
          onChange={(event) => onScrub(Number(event.target.value))}
          aria-label="Scrub timeline playhead"
          aria-valuetext={`${formatFrameTime(playheadFrame, fps)} of ${formatFrameTime(totalFrames, fps)}`}
        />
      </div>
    </section>
  );
}
