import { FormEvent, useEffect, useMemo, useState } from "react";
import { createRoot } from "react-dom/client";
import { JobStatusResponse, ScriptSceneMarker, streamJob, submitVoiceoverParse } from "./api";
import "./styles.css";

const initialProject = crypto.randomUUID();

function formatTime(ms: number): string {
  const seconds = Math.floor(ms / 1000);
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}.${String(ms % 1000).padStart(3, "0")}`;
}

function SceneTimeline({ scenes, duration }: { scenes: ScriptSceneMarker[]; duration: number }) {
  if (!scenes.length) return null;
  return <section className="card"><h2>Assembly preview</h2><div className="timeline">
    {scenes.map((scene) => <article key={scene.scene_id} className="scene" style={{ left: `${scene.start_time_ms / duration * 100}%`, width: `${scene.duration_ms / duration * 100}%` }} title={scene.suggested_visual_prompt}>
      <strong>{scene.index + 1}</strong><span>{scene.text}</span><small>{formatTime(scene.start_time_ms)} — {formatTime(scene.end_time_ms)}</small>
    </article>)}
  </div><ol className="scene-list">{scenes.map((scene) => <li key={scene.scene_id}><b>Scene {scene.index + 1}</b> {scene.text}<div>{scene.extracted_keywords.map((keyword) => <em key={keyword}>{keyword}</em>)}</div><small>{scene.suggested_visual_prompt}</small></li>)}</ol></section>;
}

function App() {
  const [projectId] = useState(initialProject);
  const [scriptText, setScriptText] = useState("");
  const [audioFile, setAudioFile] = useState<File | null>(null);
  const [keywords, setKeywords] = useState(true);
  const [job, setJob] = useState<JobStatusResponse | null>(null);
  const [notice, setNotice] = useState("Ready for a narration and script.");
  const complete = useMemo(() => job?.status === "completed" ? job.result : null, [job]);

  useEffect(() => () => undefined, []);
  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!audioFile) return setNotice("Choose an MP3 or WAV narration file first.");
    try {
      setJob(null); setNotice("Uploading narration and creating server-side job…");
      const accepted = await submitVoiceoverParse({ projectId, scriptText, audioFile, silenceThresholdDb: -40, minSilenceDurationMs: 300, extractKeywords: keywords });
      const close = streamJob(accepted.job_id, (status) => { setJob(status); setNotice(status.current_step); }, setNotice);
      window.addEventListener("beforeunload", close, { once: true });
    } catch (error) { setNotice(`Could not submit: ${String(error)}`); }
  }

  return <main><header><p className="eyebrow">REA STUDIO / ASSEMBLY</p><h1>Voiceover first-cut</h1><p>Server-side narration analysis creates scene markers and visual prompts for review.</p></header>
  <section className="card"><form onSubmit={submit}><label>Narration audio<input type="file" accept="audio/mpeg,audio/wav,.mp3,.wav" onChange={(event) => setAudioFile(event.target.files?.[0] ?? null)} /></label>
    <label>Script narration<textarea required value={scriptText} onChange={(event) => setScriptText(event.target.value)} placeholder="Paste the full narration script…" /></label>
    <label className="toggle"><input type="checkbox" checked={keywords} onChange={(event) => setKeywords(event.target.checked)} /> Extract local keywords</label>
    <button type="submit">Create assembly job</button></form><p className="notice">{notice}</p>
    {job && <div className={`job ${job.status}`}><div><b>{job.status}</b><span>{job.progress_percentage.toFixed(1)}%</span></div><progress value={job.progress_percentage} max="100" />{job.error_message && <p>{job.error_message}</p>}</div>}</section>
  {complete && <SceneTimeline scenes={complete.scenes} duration={complete.total_duration_ms} />}</main>;
}

createRoot(document.getElementById("root")!).render(<App />);
