const configuredOrigin = import.meta.env.VITE_API_BASE_URL ?? "http://localhost:8000";
const backendUrl = new URL(configuredOrigin);
if (!['http:', 'https:'].includes(backendUrl.protocol) ||
    backendUrl.origin !== configuredOrigin) {
  throw new Error('VITE_API_BASE_URL must be an HTTP(S) origin without a path, trailing slash, or whitespace.');
}
export const API_BASE = `${backendUrl.origin}/api/v1/jobs/voiceover`;

export type JobState = "queued" | "processing" | "completed" | "failed";

export interface ScriptSceneMarker {
  scene_id: string;
  index: number;
  text: string;
  start_time_ms: number;
  end_time_ms: number;
  duration_ms: number;
  extracted_keywords: string[];
  suggested_visual_prompt: string;
}

export interface VoiceoverParseResult {
  project_id: string;
  job_id: string;
  total_duration_ms: number;
  scenes: ScriptSceneMarker[];
  audio_metadata: { sample_rate: number; channels: number; format: "mp3" | "wav" };
}

export interface JobStatusResponse {
  job_id: string;
  status: JobState;
  progress_percentage: number;
  current_step: string;
  error_message: string | null;
  result: VoiceoverParseResult | null;
}

export interface VoiceoverParseInput {
  projectId: string;
  scriptText: string;
  audioFile: File;
  silenceThresholdDb: number;
  minSilenceDurationMs: number;
  extractKeywords: boolean;
}

export async function submitVoiceoverParse(input: VoiceoverParseInput): Promise<{ job_id: string; status_url: string }> {
  const form = new FormData();
  form.append("metadata", JSON.stringify({
    project_id: input.projectId,
    script_text: input.scriptText,
    options: {
      silence_threshold_db: input.silenceThresholdDb,
      min_silence_duration_ms: input.minSilenceDurationMs,
      extract_keywords: input.extractKeywords,
    },
  }));
  form.append("audio_file", input.audioFile);
  const response = await fetch(`${API_BASE}/parse`, { method: "POST", body: form });
  if (!response.ok) throw new Error(await response.text());
  return response.json();
}

export async function getJob(jobId: string): Promise<JobStatusResponse> {
  const response = await fetch(`${API_BASE}/${jobId}`);
  if (!response.ok) throw new Error(await response.text());
  return response.json();
}

export function streamJob(jobId: string, onStatus: (status: JobStatusResponse) => void, onFailure: (message: string) => void): () => void {
  const source = new EventSource(`${API_BASE}/${jobId}/stream`);
  source.addEventListener("status", (event) => {
    const status = JSON.parse((event as MessageEvent<string>).data) as JobStatusResponse;
    onStatus(status);
    if (status.status === "completed" || status.status === "failed") source.close();
  });
  source.onerror = () => {
    source.close();
    onFailure("Live job connection ended. Refreshing status once…");
    void getJob(jobId).then(onStatus).catch((error: unknown) => onFailure(String(error)));
  };
  return () => source.close();
}
