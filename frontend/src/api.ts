const configuredOrigin = import.meta.env.VITE_API_BASE_URL ?? "http://localhost:8000";
const backendUrl = new URL(configuredOrigin);
if (!["http:", "https:"].includes(backendUrl.protocol) || backendUrl.origin !== configuredOrigin) {
  throw new Error("VITE_API_BASE_URL must be an HTTP(S) origin without a path, trailing slash, or whitespace.");
}
export const API_HOST = backendUrl.origin;
export const API_BASE = API_HOST + "/api/v1/jobs/voiceover";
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
  trim_start?: number;
  trim_end?: number;
  speed?: number;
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

export interface ExportRequest {
  project_id: string;
  scenes: ScriptSceneMarker[];
  resolution?: string;
  fps?: number;
}

export interface ExportResult {
  project_id: string;
  job_id: string;
  output_url: string;
  file_name: string;
  total_duration_ms: number;
  resolution: string;
  fps: number;
  scene_count: number;
}

export interface ExportJobStatusResponse {
  job_id: string;
  status: JobState;
  progress_percentage: number;
  current_step: string;
  error_message: string | null;
  result: ExportResult | null;
}

export type EditorMediaType = "video" | "image" | "audio";

export interface EditorAssetUploadResponse {
  asset_id: string;
  file_name: string;
  media_type: EditorMediaType;
  size_bytes: number;
}

export interface EditorExportClipInput {
  clip_id: string;
  asset_id: string;
  start_frame: number;
  duration_frames: number;
  source_start_frame: number;
  source_duration_frames: number;
  trim_in_frames: number;
  trim_out_frames: number;
  speed: number;
  gain: number;
  pan: number;
  fade_in_frames: number;
  fade_out_frames: number;
}

export interface EditorExportTrackInput {
  track_id: string;
  lane: "visual" | "audio";
  track_type: "visual" | "audio";
  order: number;
  muted: boolean;
  solo: boolean;
  /** Effective state computed by the editor; older clients may omit it. */
  enabled?: boolean;
  clips: EditorExportClipInput[];
}

export interface EditorExportRequest {
  project_id: string;
  timeline_fps: number;
  settings: {
    resolution: "1280x720" | "1920x1080" | "3840x2160";
    fps: number;
    format: "mp4";
    video_codec: "libx264";
    audio_codec: "aac";
    crf: number;
  };
  tracks: EditorExportTrackInput[];
}

export interface EditorExportResult {
  project_id: string;
  job_id: string;
  file_name: string;
  output_url: string;
  total_duration_ms: number;
  resolution: string;
  fps: number;
  clip_count: number;
}

export interface EditorExportJobStatusResponse {
  job_id: string;
  status: JobState | "cancelled";
  progress_percentage: number;
  current_step: string;
  error_message: string | null;
  result: EditorExportResult | null;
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
  if (!response.ok) {
    const errorText = await response.text();
    throw new Error(errorText || `HTTP ${response.status}`);
  }
  return response.json();
}

export async function getJob(jobId: string): Promise<JobStatusResponse> {
  const response = await fetch(`${API_BASE}/${jobId}`);
  if (!response.ok) throw new Error(await response.text());
  return response.json();
}

export function streamJob(
  jobId: string,
  onStatus: (status: JobStatusResponse) => void,
  onNotice: (message: string) => void
): () => void {
  let isClosed = false;
  let pollTimer: number | null = null;
  const source = new EventSource(`${API_BASE}/${jobId}/stream`);

  source.addEventListener("status", (event) => {
    if (isClosed) return;
    try {
      const status = JSON.parse((event as MessageEvent<string>).data) as JobStatusResponse;
      onStatus(status);
      if (status.status === "completed" || status.status === "failed") {
        isClosed = true;
        source.close();
      }
    } catch (e) {
      console.error("Failed to parse status event", e);
    }
  });

  source.onerror = () => {
    if (isClosed) return;
    source.close();
    onNotice("Stream reconnecting / polling backend status…");
    pollTimer = window.setInterval(async () => {
      if (isClosed) {
        if (pollTimer) clearInterval(pollTimer);
        return;
      }
      try {
        const status = await getJob(jobId);
        onStatus(status);
        if (status.status === "completed" || status.status === "failed") {
          isClosed = true;
          if (pollTimer) clearInterval(pollTimer);
        }
      } catch (error) {
        onNotice(`Polling error: ${String(error)}`);
      }
    }, 800);
  };

  return () => {
    isClosed = true;
    source.close();
    if (pollTimer) clearInterval(pollTimer);
  };
}

// --- Export API Client ---

export async function submitExport(input: ExportRequest): Promise<{ job_id: string; status_url: string }> {
  const response = await fetch(`${API_HOST}/api/v1/jobs/export`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(input),
  });
  if (!response.ok) {
    const errorText = await response.text();
    throw new Error(errorText || `HTTP ${response.status}`);
  }
  return response.json();
}

export async function getExportJob(jobId: string): Promise<ExportJobStatusResponse> {
  const response = await fetch(`${API_HOST}/api/v1/jobs/export/${jobId}`);
  if (!response.ok) throw new Error(await response.text());
  return response.json();
}

export function streamExportJob(
  jobId: string,
  onStatus: (status: ExportJobStatusResponse) => void,
  onNotice: (message: string) => void
): () => void {
  let isClosed = false;
  let pollTimer: number | null = null;
  const source = new EventSource(`${API_HOST}/api/v1/jobs/export/${jobId}/stream`);

  source.addEventListener("status", (event) => {
    if (isClosed) return;
    try {
      const status = JSON.parse((event as MessageEvent<string>).data) as ExportJobStatusResponse;
      onStatus(status);
      if (status.status === "completed" || status.status === "failed") {
        isClosed = true;
        source.close();
      }
    } catch (e) {
      console.error("Failed to parse export status event", e);
    }
  });

  source.onerror = () => {
    if (isClosed) return;
    source.close();
    onNotice("Export stream reconnecting / polling backend status…");
    pollTimer = window.setInterval(async () => {
      if (isClosed) {
        if (pollTimer) clearInterval(pollTimer);
        return;
      }
      try {
        const status = await getExportJob(jobId);
        onStatus(status);
        if (status.status === "completed" || status.status === "failed") {
          isClosed = true;
          if (pollTimer) clearInterval(pollTimer);
        }
      } catch (error) {
        onNotice(`Polling error: ${String(error)}`);
      }
    }, 800);
  };

  return () => {
    isClosed = true;
    source.close();
    if (pollTimer) clearInterval(pollTimer);
  };
}

export async function uploadEditorAsset(
  file: Blob,
  fileName: string,
  onProgress?: (progressPercentage: number) => void
): Promise<EditorAssetUploadResponse> {
  return new Promise((resolve, reject) => {
    const form = new FormData();
    form.append("file", file, fileName);
    const request = new XMLHttpRequest();
    request.open("POST", `${API_HOST}/api/v1/editor/assets`);
    request.upload.onprogress = (event) => {
      if (event.lengthComputable) onProgress?.(Math.min(100, (event.loaded / event.total) * 100));
    };
    request.onerror = () => reject(new Error("Could not connect to the media upload service."));
    request.onabort = () => reject(new Error("Media upload was cancelled."));
    request.onload = () => {
      let payload: EditorAssetUploadResponse | { detail?: string };
      try {
        payload = JSON.parse(request.responseText) as EditorAssetUploadResponse | { detail?: string };
      } catch {
        reject(new Error(`Media upload returned an invalid response (HTTP ${request.status}).`));
        return;
      }
      if (request.status < 200 || request.status >= 300) {
        reject(new Error("detail" in payload && payload.detail ? payload.detail : `Media upload failed (HTTP ${request.status}).`));
        return;
      }
      onProgress?.(100);
      resolve(payload as EditorAssetUploadResponse);
    };
    request.send(form);
  });
}

export async function submitEditorExport(input: EditorExportRequest): Promise<{ job_id: string; status_url: string }> {
  const response = await fetch(`${API_HOST}/api/v1/editor/export`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(input),
  });
  if (!response.ok) {
    const errorText = await response.text();
    throw new Error(errorText || `HTTP ${response.status}`);
  }
  return response.json();
}

export async function getEditorExportJob(jobId: string): Promise<EditorExportJobStatusResponse> {
  const response = await fetch(`${API_HOST}/api/v1/jobs/${encodeURIComponent(jobId)}`);
  if (!response.ok) throw new Error(`Could not read export progress (HTTP ${response.status}).`);
  return response.json();
}

export async function cancelEditorExport(jobId: string): Promise<EditorExportJobStatusResponse> {
  const response = await fetch(`${API_HOST}/api/v1/jobs/${encodeURIComponent(jobId)}/cancel`, { method: "POST" });
  if (!response.ok) throw new Error(`Could not cancel the export (HTTP ${response.status}).`);
  return response.json();
}

export function editorExportDownloadUrl(jobId: string): string {
  return `${API_HOST}/api/v1/jobs/${encodeURIComponent(jobId)}/download`;
}
