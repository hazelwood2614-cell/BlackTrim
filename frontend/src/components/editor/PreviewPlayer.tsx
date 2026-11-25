import { useEffect, useRef } from "react";
import {
  activeClipAtFrame,
  clipFadeEnvelope,
  clipEndFrame,
  formatFrameTime,
  sourceFrameAtTimelineFrame,
  timelineFrameAtSourceFrame,
} from "./model";
import type { TimelineClip } from "./model";

interface PreviewPlayerProps {
  clips: TimelineClip[];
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

function seekToFrame(
  media: HTMLMediaElement | null,
  clip: TimelineClip | null,
  timelineFrame: number,
  fps: number
) {
  if (!media || !clip || media.readyState < HTMLMediaElement.HAVE_METADATA) return;
  const target = sourceFrameAtTimelineFrame(clip, timelineFrame) / fps;
  if (Math.abs(media.currentTime - target) > 0.025) {
    try {
      media.currentTime = target;
    } catch {
      // Some browsers reject a seek until the first media frame has decoded.
    }
  }
}

export function PreviewPlayer({
  clips,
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
  const videoRef = useRef<HTMLVideoElement>(null);
  const audioRef = useRef<HTMLAudioElement>(null);
  const audioContextRef = useRef<AudioContext | null>(null);
  const audioGraphsRef = useRef(new WeakMap<HTMLMediaElement, MediaAudioGraph>());
  const fallbackReportedRef = useRef(false);
  const mountedRef = useRef(false);
  const visualClip = activeClipAtFrame(clips, "visual", playheadFrame);
  const audioClip = activeClipAtFrame(clips, "audio", playheadFrame);
  const videoClip = visualClip?.sourceType === "video" ? visualClip : null;
  const imageClip = visualClip?.sourceType === "image" ? visualClip : null;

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
      reportFallback("Web Audio controls are unavailable in this browser; preview is using native volume where possible.");
      return null;
    }
  }

  function applyMediaControls(media: HTMLMediaElement | null, clip: TimelineClip | null, frame: number) {
    if (!media || !clip) return;
    media.playbackRate = Math.max(0.5, Math.min(2, clip.speed || 1));
    if ("preservesPitch" in media) media.preservesPitch = true;

    const envelope = clipFadeEnvelope(clip, frame);
    const effectiveGain = Math.max(0, Math.min(4, clip.gain)) * envelope;
    const effectivePan = Math.max(-1, Math.min(1, clip.pan));
    const graph = getMediaAudioGraph(media);
    const context = audioContextRef.current;
    if (graph && context) {
      graph.gain.gain.setTargetAtTime(effectiveGain, context.currentTime, 0.015);
      if (graph.panner) graph.panner.pan.setTargetAtTime(effectivePan, context.currentTime, 0.015);
      else if (effectivePan !== 0) reportFallback("Stereo panning is not supported by this browser; gain and fades remain active.");
    } else {
      media.volume = Math.max(0, Math.min(1, effectiveGain));
      if (effectivePan !== 0) reportFallback("Stereo panning and gain above 100% require Web Audio support; native volume is being used.");
    }
  }

  function playElement(media: HTMLMediaElement | null) {
    if (!media) return;
    void media.play().catch(() => {
      onPlaybackIssue("The browser could not start media playback. Press Play to try again.");
    });
  }

  function handleVideoReady() {
    seekToFrame(videoRef.current, videoClip, playheadFrame, fps);
    applyMediaControls(videoRef.current, videoClip, playheadFrame);
    if (isPlaying) playElement(videoRef.current);
  }

  function handleAudioReady() {
    seekToFrame(audioRef.current, audioClip, playheadFrame, fps);
    applyMediaControls(audioRef.current, audioClip, playheadFrame);
    if (isPlaying) playElement(audioRef.current);
  }

  function handlePlaybackToggle() {
    if (isPlaying) {
      onPlaybackEnd();
      return;
    }
    applyMediaControls(videoRef.current, videoClip, playheadFrame);
    applyMediaControls(audioRef.current, audioClip, playheadFrame);
    if (audioContextRef.current?.state === "suspended") {
      void audioContextRef.current.resume().catch(() => reportFallback("The browser blocked enhanced audio controls; native volume will be used."));
    }
    onTogglePlayback();
    playElement(videoRef.current);
    playElement(audioRef.current);
  }

  useEffect(() => {
    const video = videoRef.current;
    const audio = audioRef.current;
    seekToFrame(video, videoClip, playheadFrame, fps);
    seekToFrame(audio, audioClip, playheadFrame, fps);
    applyMediaControls(video, videoClip, playheadFrame);
    applyMediaControls(audio, audioClip, playheadFrame);

    if (isPlaying) {
      playElement(video);
      playElement(audio);
    } else {
      video?.pause();
      audio?.pause();
    }
  }, [videoClip, audioClip, isPlaying, fps]);

  useEffect(() => {
    if (isPlaying) return;
    seekToFrame(videoRef.current, videoClip, playheadFrame, fps);
    seekToFrame(audioRef.current, audioClip, playheadFrame, fps);
  }, [playheadFrame, isPlaying, videoClip, audioClip, fps]);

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

    const tick = (now: number) => {
      const media = videoClip ? videoRef.current : audioClip ? audioRef.current : null;
      const mediaClip = videoClip ?? audioClip;
      let nextFrame: number;

      if (media && mediaClip && media.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA && !media.paused && !media.ended) {
        const sourceFrame = Math.round(media.currentTime * fps);
        nextFrame = timelineFrameAtSourceFrame(mediaClip, sourceFrame);
        nextFrame = Math.max(mediaClip.timelineStartFrame, Math.min(clipEndFrame(mediaClip) - 1, nextFrame));
      } else {
        nextFrame = startFrame + ((now - startTime) / 1000) * fps;
      }

      applyMediaControls(videoRef.current, videoClip, nextFrame);
      applyMediaControls(audioRef.current, audioClip, nextFrame);

      if (videoClip && audioClip) {
        const audio = audioRef.current;
        if (audio && audio.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA && !audio.paused) {
          const targetSeconds = sourceFrameAtTimelineFrame(audioClip, nextFrame) / fps;
          if (Math.abs(audio.currentTime - targetSeconds) > 0.12) audio.currentTime = targetSeconds;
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
  // The clock uses the playhead captured when playback starts or the active source changes.
  // It deliberately does not restart on every playhead state update.
  }, [isPlaying, videoClip, audioClip, fps, totalFrames, onPlayheadChange, onPlaybackEnd]);

  return (
    <section className="browser-preview-panel" aria-label="Preview monitor">
      <div className="editor-panel-heading preview-panel-heading">
        <div>
          <span className="editor-panel-kicker">MONITOR</span>
          <h3>Preview</h3>
        </div>
        <span className="preview-frame-rate">{fps} fps</span>
      </div>

      <div className="browser-preview-stage">
        {videoClip && (
          <video
            key={videoClip.id}
            ref={videoRef}
            src={videoClip.sourceUrl}
            playsInline
            preload="auto"
            aria-label={`Video preview: ${videoClip.name}`}
            onLoadedMetadata={handleVideoReady}
            onError={() => onPlaybackIssue(`Could not preview ${videoClip.name}.`)}
          />
        )}
        {imageClip && <img src={imageClip.sourceUrl} alt={`Preview: ${imageClip.name}`} />}
        {!visualClip && (
          <div className="preview-stage-empty">
            <span className="preview-empty-glyph" aria-hidden="true">◫</span>
            <strong>{audioClip ? "Audio preview" : "No visual at this position"}</strong>
            <span>{audioClip ? audioClip.name : "Add a video or image to the visual track."}</span>
          </div>
        )}
        {audioClip && (
          <audio
            key={audioClip.id}
            ref={audioRef}
            className="browser-preview-audio"
            src={audioClip.sourceUrl}
            preload="auto"
            aria-hidden="true"
            onLoadedMetadata={handleAudioReady}
            onError={() => onPlaybackIssue(`Could not play ${audioClip.name}.`)}
          />
        )}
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
          onPointerDown={() => {
            if (isPlaying) onPlaybackEnd();
          }}
          onChange={(event) => onScrub(Number(event.target.value))}
          aria-label="Scrub timeline playhead"
          aria-valuetext={`${formatFrameTime(playheadFrame, fps)} of ${formatFrameTime(totalFrames, fps)}`}
        />
      </div>
    </section>
  );
}
