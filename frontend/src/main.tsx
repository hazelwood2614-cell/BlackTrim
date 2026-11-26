import { FormEvent, useEffect, useMemo, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import * as Sentry from "@sentry/react";
import { TutorialDropdown } from "./components/TutorialDropdown";
import { EDITOR_TUTORIALS, MAIN_PAGE_TUTORIALS } from "./components/tutorialContent";
import { BrowserEditor } from "./components/editor/BrowserEditor";
import {
  API_HOST,
  API_CONFIGURATION_ERROR,
  ExportJobStatusResponse,
  JobStatusResponse,
  ScriptSceneMarker,
  streamExportJob,
  streamJob,
  submitExport,
  submitVoiceoverParse,
} from "./api";
import "./styles.css";

const sentryDsn = import.meta.env.VITE_SENTRY_DSN_FRONTEND;
if (sentryDsn) {
  Sentry.init({
    dsn: sentryDsn,
    integrations: [Sentry.browserTracingIntegration()],
    tracesSampleRate: 1.0,
  });
}

const initialProject = crypto.randomUUID();

const DEMO_SCRIPT = `The abandoned observatory stood silently against the stormy night sky.
Lightning illuminated the fractured glass of the celestial dome, revealing forgotten brass instruments.
Deep within the subterranean archives, an ancient mechanism began to turn with quiet precision.
A celestial map projected starlight across the stone walls, pointing toward an uncharted coordinate.`;

const SPEED_OPTIONS = [0.5, 1.0, 1.5, 2.0, 4.0];

type WorkspaceView = "voiceover" | "editor";

function createSilentWav(durationSeconds: number, sampleRate = 44100): File {
  const numChannels = 1;
  const bytesPerSample = 2; // 16-bit PCM
  const totalSamples = Math.max(sampleRate, Math.floor(sampleRate * durationSeconds));
  const dataSize = totalSamples * numChannels * bytesPerSample;
  const buffer = new ArrayBuffer(44 + dataSize);
  const view = new DataView(buffer);

  // RIFF Chunk
  view.setUint32(0, 0x52494646, false); // "RIFF"
  view.setUint32(4, 36 + dataSize, true);
  view.setUint32(8, 0x57415645, false); // "WAVE"

  // fmt sub-chunk
  view.setUint32(12, 0x666d7420, false); // "fmt "
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true); // PCM
  view.setUint16(22, numChannels, true);
  view.setUint32(24, sampleRate, true);
  view.setUint32(28, sampleRate * numChannels * bytesPerSample, true);
  view.setUint16(32, numChannels * bytesPerSample, true);
  view.setUint16(34, 16, true);

  // data sub-chunk
  view.setUint32(36, 0x64617461, false); // "data"
  view.setUint32(40, dataSize, true);

  return new File([buffer], "synthesized_voiceover.wav", { type: "audio/wav" });
}

function formatTime(ms: number): string {
  const safeMs = Math.max(0, ms);
  const seconds = Math.floor(safeMs / 1000);
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}.${String(safeMs % 1000).padStart(3, "0")}`;
}

interface SceneTimelineProps {
  scenes: ScriptSceneMarker[];
  totalRawDuration: number;
  onUpdateScene: (index: number, updates: Partial<ScriptSceneMarker>) => void;
  onExport: () => void;
  onCancelExportSubmission: () => void;
  onRetryExportStatus: (jobId: string) => void;
  isExporting: boolean;
  isCheckingExportStatus: boolean;
  exportJob: ExportJobStatusResponse | null;
  exportNotice: string;
  exportError: string;
  resolution: string;
  setResolution: (res: string) => void;
  fps: number;
  setFps: (fps: number) => void;
}

function SceneTimeline({
  scenes,
  totalRawDuration,
  onUpdateScene,
  onExport,
  onCancelExportSubmission,
  onRetryExportStatus,
  isExporting,
  isCheckingExportStatus,
  exportJob,
  exportNotice,
  exportError,
  resolution,
  setResolution,
  fps,
  setFps,
}: SceneTimelineProps) {
  if (!scenes.length) return null;

  const effectiveTotalMs = useMemo(() => {
    return scenes.reduce((sum, s) => {
      const active = Math.max(100, s.duration_ms - (s.trim_start ?? 0) - (s.trim_end ?? 0));
      return sum + Math.round(active / (s.speed ?? 1.0));
    }, 0);
  }, [scenes]);

  return (
    <section className="card timeline-section">
      <div className="section-header">
        <div>
          <h2>Assembly Timeline & Video Export</h2>
          <p className="section-subtext">
            Adjust trim and speed before rendering. This view creates storyboard scene cards from the script and visual prompts; uploaded narration is included when available.
          </p>
        </div>
        <div className="timeline-meta-badges">
          <span className="badge">{scenes.length} Scenes</span>
          <span className="badge badge-accent">
            {(effectiveTotalMs / 1000).toFixed(1)}s render duration
          </span>
          {effectiveTotalMs !== totalRawDuration && (
            <span className="badge badge-subtle">
              (orig: {(totalRawDuration / 1000).toFixed(1)}s)
            </span>
          )}
        </div>
      </div>

      {/* Visual Timeline Bar */}
      <div className="timeline-container">
        <div className="timeline">
          {scenes.map((scene, idx) => {
            const trimStart = scene.trim_start ?? 0;
            const trimEnd = scene.trim_end ?? 0;
            const speed = scene.speed ?? 1.0;
            const activeDuration = Math.max(100, scene.duration_ms - trimStart - trimEnd);
            const effectiveSceneMs = Math.round(activeDuration / speed);
            const startPct = (scene.start_time_ms / totalRawDuration) * 100;
            const widthPct = Math.max(3, (scene.duration_ms / totalRawDuration) * 100);

            const trimStartPct = (trimStart / scene.duration_ms) * 100;
            const trimEndPct = (trimEnd / scene.duration_ms) * 100;

            return (
              <article
                key={scene.scene_id}
                className={`scene ${speed !== 1.0 ? "is-remapped" : ""}`}
                style={{
                  left: `${startPct}%`,
                  width: `${widthPct}%`,
                }}
                title={`Scene #${idx + 1}: ${scene.text}`}
              >
                {/* Trimmed region indicator - start */}
                {trimStartPct > 0 && (
                  <div
                    className="trim-overlay trim-overlay-left"
                    style={{ width: `${Math.min(100, trimStartPct)}%` }}
                    title={`Trimmed start: ${trimStart}ms`}
                  />
                )}

                {/* Trimmed region indicator - end */}
                {trimEndPct > 0 && (
                  <div
                    className="trim-overlay trim-overlay-right"
                    style={{ width: `${Math.min(100, trimEndPct)}%` }}
                    title={`Trimmed end: ${trimEnd}ms`}
                  />
                )}

                <div className="scene-bar-header">
                  <strong>#{scene.index + 1}</strong>
                  <div className="scene-badges">
                    {speed !== 1.0 && <span className="speed-pill-tiny">{speed}x</span>}
                    <span className="scene-duration">{(effectiveSceneMs / 1000).toFixed(1)}s</span>
                  </div>
                </div>
                <span className="scene-text-preview">{scene.text}</span>
              </article>
            );
          })}
        </div>
      </div>

      {/* Export Action & Controls Bar */}
      <div className="export-toolbar card-inner">
        <div className="export-settings">
          <label className="inline-select">
            <span>Resolution</span>
            <select value={resolution} onChange={(e) => setResolution(e.target.value)}>
              <option value="1920x1080">1080p (Full HD)</option>
              <option value="1280x720">720p (Fast)</option>
              <option value="3840x2160">4K (Ultra HD)</option>
            </select>
          </label>
          <label className="inline-select">
            <span>Framerate</span>
            <select value={fps} onChange={(e) => setFps(Number(e.target.value))}>
              <option value={30}>30 fps</option>
              <option value={60}>60 fps</option>
              <option value={24}>24 fps (Cinematic)</option>
            </select>
          </label>
        </div>

        <div className="export-actions">
          <TutorialDropdown label="Editor Help" tutorials={EDITOR_TUTORIALS} />
          <button
            type="button"
            onClick={onExport}
            disabled={isExporting}
            className="btn-export"
          >
            {isExporting ? "Rendering Export…" : "🎬 Export Video"}
          </button>
          {isExporting && !exportJob && (
            <button type="button" className="btn-step" onClick={onCancelExportSubmission}>
              Cancel request
            </button>
          )}
        </div>
      </div>

      {/* Live Export Render Progress View */}
      {(exportJob || isExporting || exportNotice || exportError) && (
        <div
          className={`export-status-panel ${
            exportJob?.status ? `status-${exportJob.status}` : exportError ? "status-failed" : ""
          }`}
          role="status"
          aria-live="polite"
        >
          <div className="export-status-header">
            <strong>{exportJob?.job_id ? `Export Job: ${exportJob.job_id.slice(0, 8)}` : "Video export"}</strong>
            {exportJob && (
              <span className={`status-badge status-${exportJob.status}`}>
                {(exportJob.status === "processing" ? "RENDERING" : exportJob.status.toUpperCase())} ({exportJob.progress_percentage.toFixed(0)}%)
              </span>
            )}
            {!exportJob && isExporting && <span className="status-badge status-processing">SUBMITTING</span>}
            {!exportJob && exportError && <span className="status-badge status-failed">FAILED</span>}
          </div>

          {exportJob ? (
            <progress value={exportJob.progress_percentage} max="100" aria-label="Export progress" />
          ) : isExporting ? (
            <progress max="100" aria-label="Waiting for the export service" />
          ) : null}

          <p className="export-notice-text">
            {exportError ? "The export did not complete. Review the message below and retry." : exportNotice || exportJob?.current_step || "Waiting for render output…"}
          </p>

          <p className="export-format-note">Creates one storyboard card per scene marker and includes the uploaded narration when available. Add footage in Editor for a footage-based cut.</p>

          {exportJob?.status === "completed" && exportJob.result && (
            <div className="export-complete-banner">
              <div>
                <strong>✨ Render Complete!</strong>
                <p>
                  Container: <code>{exportJob.result.file_name}</code> (
                  {(exportJob.result.total_duration_ms / 1000).toFixed(1)}s,{" "}
                  {exportJob.result.resolution} @ {exportJob.result.fps}fps,{" "}
                  {exportJob.result.scene_count} scenes)
                </p>
              </div>
              <a
                href={`${API_HOST}${exportJob.result.output_url}`}
                target="_blank"
                rel="noreferrer"
                className="btn-download"
              >
                Download Video
              </a>
            </div>
          )}

          {(exportError || exportJob?.error_message) && (
            <div className="status-error" role="alert">{exportError || exportJob?.error_message}</div>
          )}
          {exportJob && ["queued", "processing"].includes(exportJob.status) && exportError && !isCheckingExportStatus && (
            <button type="button" className="btn-step" onClick={() => onRetryExportStatus(exportJob.job_id)}>
              Retry export status check
            </button>
          )}
        </div>
      )}

      {/* Interactive Scene Cards List */}
      <h3 className="section-title">Scene Markers & Clip Tuning</h3>
      <ol className="scene-list">
        {scenes.map((scene, idx) => {
          const trimStart = scene.trim_start ?? 0;
          const trimEnd = scene.trim_end ?? 0;
          const speed = scene.speed ?? 1.0;
          const maxTrim = Math.max(0, scene.duration_ms - 100);
          const activeDuration = Math.max(100, scene.duration_ms - trimStart - trimEnd);
          const effectiveMs = Math.round(activeDuration / speed);

          const activeStartMs = scene.start_time_ms + trimStart;
          const activeEndMs = scene.end_time_ms - trimEnd;

          return (
            <li key={scene.scene_id} className="scene-card">
              <div className="scene-card-header">
                <div>
                  <b className="scene-title">Scene #{idx + 1}</b>
                  <span className="scene-timing-info">
                    {formatTime(activeStartMs)} — {formatTime(activeEndMs)}
                    <small>({(effectiveMs / 1000).toFixed(2)}s active @ {speed}x)</small>
                  </span>
                </div>
                <div className="speed-badge-wrap">
                  <span className="speed-chip">Speed: {speed}x</span>
                </div>
              </div>

              <p className="scene-script-text">{scene.text}</p>

              {/* Clip Trimming Controls */}
              <div className="trim-controls-grid">
                {/* Trim Start */}
                <div className="trim-group">
                  <div className="trim-group-label">
                    <span>Trim In (Start)</span>
                    <code>+{trimStart} ms</code>
                  </div>
                  <div className="trim-actions">
                    <button
                      type="button"
                      className="btn-step"
                      onClick={() =>
                        onUpdateScene(idx, {
                          trim_start: Math.max(0, trimStart - 200),
                        })
                      }
                    >
                      -200ms
                    </button>
                    <button
                      type="button"
                      className="btn-step"
                      onClick={() =>
                        onUpdateScene(idx, {
                          trim_start: Math.min(maxTrim - trimEnd, trimStart + 200),
                        })
                      }
                    >
                      +200ms
                    </button>
                    {trimStart > 0 && (
                      <button
                        type="button"
                        className="btn-step btn-reset"
                        onClick={() => onUpdateScene(idx, { trim_start: 0 })}
                      >
                        Reset
                      </button>
                    )}
                  </div>
                  <input
                    type="range"
                    min="0"
                    max={Math.max(0, maxTrim - trimEnd)}
                    step="50"
                    value={trimStart}
                    onChange={(e) =>
                      onUpdateScene(idx, { trim_start: Number(e.target.value) })
                    }
                  />
                </div>

                {/* Trim End */}
                <div className="trim-group">
                  <div className="trim-group-label">
                    <span>Trim Out (End)</span>
                    <code>-{trimEnd} ms</code>
                  </div>
                  <div className="trim-actions">
                    <button
                      type="button"
                      className="btn-step"
                      onClick={() =>
                        onUpdateScene(idx, {
                          trim_end: Math.max(0, trimEnd - 200),
                        })
                      }
                    >
                      -200ms
                    </button>
                    <button
                      type="button"
                      className="btn-step"
                      onClick={() =>
                        onUpdateScene(idx, {
                          trim_end: Math.min(maxTrim - trimStart, trimEnd + 200),
                        })
                      }
                    >
                      +200ms
                    </button>
                    {trimEnd > 0 && (
                      <button
                        type="button"
                        className="btn-step btn-reset"
                        onClick={() => onUpdateScene(idx, { trim_end: 0 })}
                      >
                        Reset
                      </button>
                    )}
                  </div>
                  <input
                    type="range"
                    min="0"
                    max={Math.max(0, maxTrim - trimStart)}
                    step="50"
                    value={trimEnd}
                    onChange={(e) =>
                      onUpdateScene(idx, { trim_end: Number(e.target.value) })
                    }
                  />
                </div>
              </div>

              {/* Speed Remapping Controls */}
              <div className="speed-remapping-row">
                <span className="control-label">Speed Remapping:</span>
                <div className="speed-pills">
                  {SPEED_OPTIONS.map((opt) => (
                    <button
                      key={opt}
                      type="button"
                      className={`speed-pill ${speed === opt ? "is-active" : ""}`}
                      onClick={() => onUpdateScene(idx, { speed: opt })}
                    >
                      {opt.toFixed(1)}x
                    </button>
                  ))}
                </div>
                <span className="speed-calc-note">
                  Orig: {(scene.duration_ms / 1000).toFixed(1)}s &rarr; Playback:{" "}
                  <strong>{(effectiveMs / 1000).toFixed(2)}s</strong>
                </span>
              </div>

              {scene.extracted_keywords.length > 0 && (
                <div className="scene-keywords">
                  {scene.extracted_keywords.map((keyword) => (
                    <span key={keyword} className="keyword-chip">
                      {keyword}
                    </span>
                  ))}
                </div>
              )}

              <div className="visual-prompt">
                <label>Suggested Visual Prompt:</label>
                <code>{scene.suggested_visual_prompt}</code>
              </div>
            </li>
          );
        })}
      </ol>
    </section>
  );
}

function App() {
  const [activeView, setActiveView] = useState<WorkspaceView>("voiceover");
  const [projectId] = useState(initialProject);
  const [scriptText, setScriptText] = useState("");
  const [audioFile, setAudioFile] = useState<File | null>(null);
  const [keywords, setKeywords] = useState(true);
  const [job, setJob] = useState<JobStatusResponse | null>(null);
  const [voiceoverStatusError, setVoiceoverStatusError] = useState("");
  const [notice, setNotice] = useState("Ready for narration audio and script.");
  const [isSubmitting, setIsSubmitting] = useState(false);

  // Editable scenes state
  const [editableScenes, setEditableScenes] = useState<ScriptSceneMarker[]>([]);

  // Export state
  const [isExporting, setIsExporting] = useState(false);
  const [exportJob, setExportJob] = useState<ExportJobStatusResponse | null>(null);
  const [exportNotice, setExportNotice] = useState("");
  const [exportError, setExportError] = useState("");
  const [exportResolution, setExportResolution] = useState("1920x1080");
  const [exportFps, setExportFps] = useState(30);
  const exportStreamCloseRef = useRef<(() => void) | null>(null);
  const voiceoverStreamCloseRef = useRef<(() => void) | null>(null);
  const parseSubmissionControllerRef = useRef<AbortController | null>(null);
  const assemblySubmissionControllerRef = useRef<AbortController | null>(null);

  const complete = useMemo(() => (job?.status === "completed" ? job.result : null), [job]);

  useEffect(() => {
    if (complete?.scenes) {
      setEditableScenes(
        complete.scenes.map((s) => ({
          ...s,
          trim_start: s.trim_start ?? 0,
          trim_end: s.trim_end ?? 0,
          speed: s.speed ?? 1.0,
        }))
      );
    }
  }, [complete]);

  useEffect(() => () => {
    parseSubmissionControllerRef.current?.abort();
    parseSubmissionControllerRef.current = null;
    assemblySubmissionControllerRef.current?.abort();
    assemblySubmissionControllerRef.current = null;
    voiceoverStreamCloseRef.current?.();
    voiceoverStreamCloseRef.current = null;
    exportStreamCloseRef.current?.();
    exportStreamCloseRef.current = null;
  }, []);

  function watchExportStatus(jobId: string) {
    exportStreamCloseRef.current?.();
    setIsExporting(true);
    setExportError("");
    const close = streamExportJob(
      jobId,
      (status) => {
        setExportJob(status);
        setExportNotice(`${status.current_step} (${status.progress_percentage.toFixed(0)}%)`);
        if (status.status === "completed" || status.status === "failed") {
          setIsExporting(false);
          if (status.status === "failed") {
            setExportError(status.error_message || "The renderer reported a failure without additional details.");
          } else {
            setExportError("");
          }
        }
      },
      (noticeMsg) => setExportNotice(noticeMsg),
      (message) => {
        setIsExporting(false);
        setExportError(message);
      }
    );
    exportStreamCloseRef.current = close;
  }

  function watchVoiceoverStatus(jobId: string) {
    voiceoverStreamCloseRef.current?.();
    setIsSubmitting(true);
    setVoiceoverStatusError("");
    const close = streamJob(
      jobId,
      (status) => {
        setJob(status);
        setNotice(`Step: ${status.current_step} (${status.progress_percentage.toFixed(0)}%)`);
        if (status.status === "completed" || status.status === "failed") setIsSubmitting(false);
      },
      (message) => setNotice(message),
      (message) => {
        setIsSubmitting(false);
        setVoiceoverStatusError(message);
        setNotice(message);
      }
    );
    voiceoverStreamCloseRef.current = close;
    window.addEventListener("beforeunload", close, { once: true });
  }

  function handleUpdateScene(index: number, updates: Partial<ScriptSceneMarker>) {
    setEditableScenes((prev) => {
      const next = [...prev];
      const target = { ...next[index], ...updates };
      const maxTrim = Math.max(0, target.duration_ms - 100);
      const trimStart = Math.max(0, Math.min(target.trim_start ?? 0, maxTrim - (target.trim_end ?? 0)));
      const trimEnd = Math.max(0, Math.min(target.trim_end ?? 0, maxTrim - trimStart));
      next[index] = {
        ...target,
        trim_start: trimStart,
        trim_end: trimEnd,
      };
      return next;
    });
  }

  async function handleExport() {
    if (isExporting) return;
    if (!editableScenes.length) {
      setExportError("There are no scene markers in the timeline. Parse a script before exporting.");
      setExportNotice("No timeline scenes available to export.");
      return;
    }
    const controller = new AbortController();
    assemblySubmissionControllerRef.current?.abort();
    assemblySubmissionControllerRef.current = controller;
    try {
      exportStreamCloseRef.current?.();
      exportStreamCloseRef.current = null;
      setIsExporting(true);
      setExportJob(null);
      setExportError("");
      setExportNotice("Connecting to the export service. A sleeping Render service may take a little while to wake up…");

      const accepted = await submitExport({
        project_id: projectId,
        scenes: editableScenes,
        resolution: exportResolution,
        fps: exportFps,
      }, audioFile, controller.signal);
      assemblySubmissionControllerRef.current = null;

      setExportJob({
        job_id: accepted.job_id,
        status: "queued",
        progress_percentage: 0,
        current_step: "Queued for scene-card rendering",
        error_message: null,
        result: null,
      });
      setExportNotice("Export job accepted. Waiting for the renderer to start…");

      watchExportStatus(accepted.job_id);
    } catch (error) {
      setIsExporting(false);
      const message = error instanceof Error ? error.message : String(error);
      setExportError(controller.signal.aborted
        ? "Export request cancelled. No new job was confirmed; check recent jobs before retrying."
        : message);
      setExportNotice(controller.signal.aborted ? "Export submission cancelled." : "Could not start the export job.");
    } finally {
      if (assemblySubmissionControllerRef.current === controller) assemblySubmissionControllerRef.current = null;
    }
  }

  function handleCancelExportSubmission() {
    assemblySubmissionControllerRef.current?.abort();
  }

  function loadDemo() {
    setScriptText(DEMO_SCRIPT);
    const demoAudio = createSilentWav(16, 44100);
    setAudioFile(demoAudio);
    setNotice(
      "Demo script and 16-second synthetic narration audio loaded. Click 'Submit Parse Job' to run."
    );
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (isSubmitting) return;
    if (!scriptText.trim()) {
      setNotice("Please enter or paste a narration script first.");
      return;
    }

    let fileToUpload = audioFile;
    if (!fileToUpload) {
      const wordCount = scriptText.trim().split(/\s+/).length;
      const estimatedSeconds = Math.max(4, Math.round((wordCount / 150) * 60));
      fileToUpload = createSilentWav(estimatedSeconds, 44100);
      setNotice(
        `No audio file uploaded; automatically synthesized ${estimatedSeconds}s placeholder WAV from script.`
      );
    }

    const controller = new AbortController();
    parseSubmissionControllerRef.current?.abort();
    parseSubmissionControllerRef.current = controller;
    voiceoverStreamCloseRef.current?.();
    voiceoverStreamCloseRef.current = null;
    try {
      setIsSubmitting(true);
      setJob(null);
      setVoiceoverStatusError("");
      setEditableScenes([]);
      setExportJob(null);
      setExportNotice("");
      setNotice("Uploading narration and creating backend job…");

      const accepted = await submitVoiceoverParse({
        projectId,
        scriptText,
        audioFile: fileToUpload,
        silenceThresholdDb: -40,
        minSilenceDurationMs: 300,
        extractKeywords: keywords,
      }, controller.signal);
      parseSubmissionControllerRef.current = null;

      setJob({
        job_id: accepted.job_id,
        status: "queued",
        progress_percentage: 0,
        current_step: "Queued for voiceover processing",
        error_message: null,
        result: null,
      });
      setNotice(`Job ${accepted.job_id} accepted. Listening for live progress…`);
      watchVoiceoverStatus(accepted.job_id);
    } catch (error) {
      setIsSubmitting(false);
      setNotice(controller.signal.aborted
        ? "Voiceover submission was cancelled. You can adjust the form and try again."
        : `Could not submit: ${error instanceof Error ? error.message : String(error)}`);
    } finally {
      if (parseSubmissionControllerRef.current === controller) parseSubmissionControllerRef.current = null;
    }
  }

  return (
    <main>
      <header className="page-header">
        <div className="page-header-copy">
          <p className="eyebrow">BLACKTRIM / AUDIO-DRIVEN ASSEMBLY</p>
          <h1>Voiceover First-Cut & Video Editor</h1>
          <p className="subtitle">
            Narration analysis parses script audio into scene markers. Fine-tune start/end trim offsets and speed coefficients, then trigger server-side video rendering.
          </p>
        </div>
      </header>

      <nav className="workspace-nav" aria-label="Main views">
        <button
          type="button"
          className={`workspace-nav-tab${activeView === "voiceover" ? " is-active" : ""}`}
          aria-current={activeView === "voiceover" ? "page" : undefined}
          onClick={() => setActiveView("voiceover")}
        >
          Voiceover First-Cut
        </button>
        <button
          type="button"
          className={`workspace-nav-tab${activeView === "editor" ? " is-active" : ""}`}
          aria-current={activeView === "editor" ? "page" : undefined}
          onClick={() => setActiveView("editor")}
        >
          Editor
        </button>
        <div className="workspace-nav-help">
          <TutorialDropdown label="Tutorials" tutorials={MAIN_PAGE_TUTORIALS} />
        </div>
      </nav>

      {activeView === "voiceover" && (
        <>
      <section className="card">
        <div className="card-top-bar">
          <div>
            <h2>Create Narration Job</h2>
            <small className="endpoint-indicator">
              Target: <code>{API_CONFIGURATION_ERROR || API_HOST}</code>
            </small>
          </div>
          <button type="button" className="btn-secondary" onClick={loadDemo}>
            Load Demo Data
          </button>
        </div>

        <form onSubmit={submit}>
          <label>
            <span>Narration Audio File (.mp3 or .wav)</span>
            <input
              type="file"
              accept="audio/mpeg,audio/wav,.mp3,.wav"
              onChange={(e) => setAudioFile(e.target.files?.[0] ?? null)}
            />
            {audioFile && (
              <span className="file-info">
                Selected: <strong>{audioFile.name}</strong> (
                {(audioFile.size / 1024).toFixed(1)} KB)
              </span>
            )}
          </label>

          <label>
            <span>Narration Script Text</span>
            <textarea
              required
              value={scriptText}
              onChange={(e) => setScriptText(e.target.value)}
              placeholder="Paste full script text here (sentences will be parsed into scene blocks)..."
            />
          </label>

          <div className="options-row">
            <label className="toggle">
              <input
                type="checkbox"
                checked={keywords}
                onChange={(e) => setKeywords(e.target.checked)}
              />
              <span>Extract keyword tags & visual prompts</span>
            </label>
          </div>

          <div className="actions-row">
            <button type="submit" disabled={isSubmitting} className="btn-primary">
              {isSubmitting ? "Processing…" : "Submit Parse Job"}
            </button>
            {isSubmitting && parseSubmissionControllerRef.current && (
              <button type="button" className="btn-step" onClick={() => parseSubmissionControllerRef.current?.abort()}>
                Cancel upload
              </button>
            )}
          </div>
        </form>

        <p className="notice" role="status">
          {notice}
        </p>

        {job && (
          <div className={`job-status-banner status-${job.status}`}>
            <div className="status-row">
              <span className="status-badge">{job.status.toUpperCase()}</span>
              <span className="status-pct">{job.progress_percentage.toFixed(1)}%</span>
            </div>
            <progress value={job.progress_percentage} max="100" />
            <div className="status-detail">{job.current_step}</div>
            {job.error_message && <div className="status-error">{job.error_message}</div>}
            {voiceoverStatusError && ["queued", "processing"].includes(job.status) && (
              <div className="status-error" role="alert">
                {voiceoverStatusError}{" "}
                <button type="button" className="btn-step" onClick={() => watchVoiceoverStatus(job.job_id)}>
                  Retry status check
                </button>
              </div>
            )}
          </div>
        )}
      </section>

      {editableScenes.length > 0 && (
        <SceneTimeline
          scenes={editableScenes}
          totalRawDuration={complete?.total_duration_ms ?? 1000}
          onUpdateScene={handleUpdateScene}
          onExport={handleExport}
          onCancelExportSubmission={handleCancelExportSubmission}
          onRetryExportStatus={watchExportStatus}
          isExporting={isExporting || Boolean(exportJob && ["queued", "processing"].includes(exportJob.status))}
          isCheckingExportStatus={isExporting}
          exportJob={exportJob}
          exportNotice={exportNotice}
          exportError={exportError}
          resolution={exportResolution}
          setResolution={setExportResolution}
          fps={exportFps}
          setFps={setExportFps}
        />
      )}
        </>
      )}
      <div hidden={activeView !== "editor"}>
        <BrowserEditor isActive={activeView === "editor"} />
      </div>
    </main>
  );
}

createRoot(document.getElementById("root")!).render(<App />);
