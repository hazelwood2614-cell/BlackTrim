const configuredOrigin = import.meta.env.VITE_API_BASE_URL;
let resolvedApiHost = "http://localhost:8000";
let apiConfigurationError: string | null = null;
if (configuredOrigin?.trim()) {
  try {
    const backendUrl = new URL(configuredOrigin);
    if (!["http:", "https:"].includes(backendUrl.protocol) || backendUrl.origin !== configuredOrigin) {
      throw new Error("Use an HTTP(S) origin only, with no path, trailing slash, or whitespace.");
    }
    resolvedApiHost = backendUrl.origin;
  } catch (error) {
    apiConfigurationError = `VITE_API_BASE_URL is invalid. ${error instanceof Error ? error.message : String(error)}`;
  }
} else if (import.meta.env.PROD) {
  apiConfigurationError = "VITE_API_BASE_URL is missing from this production build. Configure the Render backend origin and redeploy the frontend.";
}
export const API_HOST = resolvedApiHost;
export const API_CONFIGURATION_ERROR = apiConfigurationError;
export const API_BASE = API_HOST + "/api/v1/jobs/voiceover";

function requireApiConfiguration() {
  if (API_CONFIGURATION_ERROR) throw new Error(API_CONFIGURATION_ERROR);
}

async function responseError(response: Response): Promise<string> {
  const body = await response.text();
  if (!body) return `HTTP ${response.status} ${response.statusText}`;
  try {
    const payload = JSON.parse(body) as { detail?: unknown; message?: unknown };
    const detail = payload.detail ?? payload.message;
    if (typeof detail === "string") return detail;
    if (detail !== undefined) return JSON.stringify(detail);
  } catch {
    // Keep a concise excerpt from proxy and platform error pages.
  }
  if (response.headers.get("content-type")?.includes("text/html")) {
    return `The backend returned an HTML error page (HTTP ${response.status}). It may still be waking up; retry in a moment.`;
  }
  return body.slice(0, 1200);
}

class ApiResponseError extends Error {
  constructor(message: string, readonly status: number) {
    super(message);
    this.name = "ApiResponseError";
  }
}

export function isRetryableApiError(error: unknown): boolean {
  if (!(error instanceof ApiResponseError)) return true;
  return error.status === 408 || error.status === 429 || error.status >= 500;
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

async function fetchBounded(
  input: RequestInfo | URL,
  init: RequestInit,
  timeoutMs: number,
  timeoutMessage: string,
  externalSignal?: AbortSignal
): Promise<Response> {
  const controller = new AbortController();
  let timedOut = false;
  const forwardAbort = () => controller.abort();
  if (externalSignal?.aborted) controller.abort();
  else externalSignal?.addEventListener("abort", forwardAbort, { once: true });
  const timeoutId = window.setTimeout(() => {
    timedOut = true;
    controller.abort();
  }, timeoutMs);
  try {
    return await fetch(input, { ...init, signal: controller.signal });
  } catch (error) {
    if (timedOut) throw new Error(timeoutMessage);
    if (externalSignal?.aborted) throw new Error("The request was cancelled.");
    throw error;
  } finally {
    window.clearTimeout(timeoutId);
    externalSignal?.removeEventListener("abort", forwardAbort);
  }
}

async function throwIfNotOk(response: Response): Promise<void> {
  if (!response.ok) throw new ApiResponseError(await responseError(response), response.status);
}

function terminalEventMessage(data: string, defaultMessage: string): string {
  try {
    const payload = JSON.parse(data) as { detail?: unknown; message?: unknown };
    const detail = payload.detail ?? payload.message;
    if (typeof detail === "string") return detail;
  } catch {
    // The server may send a plain-text event error.
  }
  return data.trim() || defaultMessage;
}

function retryDelay(attempt: number): number {
  return Math.min(10_000, 1000 * 2 ** Math.max(0, attempt - 1));
}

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

export async function submitVoiceoverParse(input: VoiceoverParseInput, signal?: AbortSignal): Promise<{ job_id: string; status_url: string }> {
  requireApiConfiguration();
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
  let response: Response;
  try {
    response = await fetchBounded(`${API_BASE}/parse`, { method: "POST", body: form }, 180_000,
      "The voiceover upload did not finish within 3 minutes. Check the backend and retry.", signal);
  } catch (error) {
    if (signal?.aborted) throw error;
    if (error instanceof TypeError) throw new Error(`Could not reach the voiceover service at ${API_HOST}. Check backend health and CORS settings.`);
    throw error;
  }
  await throwIfNotOk(response);
  return response.json();
}

export async function getJob(jobId: string, signal?: AbortSignal): Promise<JobStatusResponse> {
  requireApiConfiguration();
  const response = await fetchBounded(`${API_BASE}/${encodeURIComponent(jobId)}`, { method: "GET" }, 20_000,
    "The voiceover status request timed out.", signal);
  await throwIfNotOk(response);
  return response.json();
}

export function streamJob(
  jobId: string,
  onStatus: (status: JobStatusResponse) => void,
  onNotice: (message: string) => void,
  onTerminalError?: (message: string) => void
): () => void {
  requireApiConfiguration();
  let isClosed = false;
  let pollTimer: number | null = null;
  let failures = 0;
  let polling = false;
  const source = new EventSource(`${API_BASE}/${jobId}/stream`);
  const close = () => {
    isClosed = true;
    source.close();
    if (pollTimer !== null) window.clearTimeout(pollTimer);
    pollTimer = null;
  };
  const terminalError = (message: string) => {
    if (isClosed) return;
    close();
    onNotice(message);
    onTerminalError?.(message);
  };
  const receiveStatus = (status: JobStatusResponse) => {
    onStatus(status);
    if (status.status === "completed" || status.status === "failed") close();
  };
  const schedulePoll = (delayMs: number) => {
    source.close();
    if (!isClosed && pollTimer === null) pollTimer = window.setTimeout(() => void poll(), delayMs);
  };
  const poll = async () => {
    pollTimer = null;
    if (isClosed || polling) return;
    polling = true;
    try {
      receiveStatus(await getJob(jobId));
      failures = 0;
      if (!isClosed) pollTimer = window.setTimeout(() => void poll(), 1500);
    } catch (error) {
      failures += 1;
      const message = errorText(error);
      if (!isRetryableApiError(error) || failures >= 6) {
        terminalError(`Voiceover job status is unavailable. ${message} Use Retry status to reconnect to this job; submit a new parse only if the job no longer exists.`);
      } else {
        onNotice(`Voiceover status check ${failures}/6 failed: ${message}. Retrying with a delay…`);
        schedulePoll(retryDelay(failures));
      }
    } finally {
      polling = false;
    }
  };

  source.addEventListener("status", (event) => {
    if (isClosed) return;
    try {
      const status = JSON.parse((event as MessageEvent<string>).data) as JobStatusResponse;
      receiveStatus(status);
    } catch (error) {
      onNotice(`Live voiceover status could not be read (${errorText(error)}); checking job status directly.`);
      schedulePoll(0);
    }
  });

  source.addEventListener("error", (event) => {
    if (isClosed) return;
    const data = (event as MessageEvent<string>).data;
    if (typeof data === "string" && data.length > 0) {
      terminalError(`Voiceover job stopped: ${terminalEventMessage(data, "The server rejected the status stream.")}`);
      return;
    }
    onNotice("Live updates disconnected. Checking the voiceover job status directly…");
    schedulePoll(0);
  });

  return () => {
    close();
  };
}

// --- Export API Client ---

export async function submitExport(input: ExportRequest, audioFile?: File | null, signal?: AbortSignal): Promise<{ job_id: string; status_url: string }> {
  requireApiConfiguration();
  const headers: HeadersInit = {};
  let body: BodyInit;
  if (audioFile) {
    const form = new FormData();
    form.append("metadata", JSON.stringify(input));
    form.append("audio_file", audioFile);
    body = form;
  } else {
    headers["Content-Type"] = "application/json";
    body = JSON.stringify(input);
  }

  let response: Response;
  try {
    response = await fetchBounded(`${API_HOST}/api/v1/jobs/export`, {
      method: "POST",
      headers,
      body,
    }, 180_000, "The assembly export request timed out after 3 minutes. The service may be waking up; check job status before retrying.", signal);
  } catch (error) {
    if (signal?.aborted) throw error;
    if (error instanceof TypeError) {
      throw new Error(`Could not reach the export service at ${API_HOST}. Check VITE_API_BASE_URL, backend health, and CORS settings.`);
    }
    throw error;
  }
  await throwIfNotOk(response);
  return await response.json() as { job_id: string; status_url: string };
}

export async function getExportJob(jobId: string, signal?: AbortSignal): Promise<ExportJobStatusResponse> {
  requireApiConfiguration();
  const response = await fetchBounded(`${API_HOST}/api/v1/jobs/export/${encodeURIComponent(jobId)}`, { method: "GET" }, 20_000,
    "The assembly export status request timed out.", signal);
  await throwIfNotOk(response);
  return response.json();
}

export function streamExportJob(
  jobId: string,
  onStatus: (status: ExportJobStatusResponse) => void,
  onNotice: (message: string) => void,
  onTerminalError?: (message: string) => void
): () => void {
  requireApiConfiguration();
  let isClosed = false;
  let source: EventSource | null = null;
  let pollTimer: number | null = null;
  let pollDelayMs = 1000;
  let polling = false;
  let failures = 0;

  const close = () => {
    isClosed = true;
    source?.close();
    if (pollTimer !== null) window.clearTimeout(pollTimer);
    pollTimer = null;
  };
  const receiveStatus = (status: ExportJobStatusResponse) => {
    onStatus(status);
    if (status.status === "completed" || status.status === "failed") close();
  };
  const terminalError = (message: string) => {
    if (isClosed) return;
    close();
    onNotice(message);
    onTerminalError?.(message);
  };
  const schedulePoll = (message: string) => {
    source?.close();
    source = null;
    onNotice(message);
    if (pollTimer === null && !isClosed) pollTimer = window.setTimeout(poll, 0);
  };
  const poll = async () => {
    pollTimer = null;
    if (isClosed || polling) return;
    polling = true;
    try {
      const status = await getExportJob(jobId);
      receiveStatus(status);
      failures = 0;
      pollDelayMs = 1500;
    } catch (error) {
      failures += 1;
      const message = errorText(error);
      if (!isRetryableApiError(error) || failures >= 6) {
        terminalError(`Export status is unavailable. ${message} Use “Retry status” to reconnect to this job.`);
        return;
      }
      onNotice(`Export status check ${failures}/6 failed: ${message}. Retrying shortly.`);
      pollDelayMs = retryDelay(failures);
    } finally {
      polling = false;
      if (!isClosed) pollTimer = window.setTimeout(poll, pollDelayMs);
    }
  };

  requireApiConfiguration();
  onNotice("Live render updates are connecting. If the backend is waking up, progress will appear as soon as it responds.");
  try {
    source = new EventSource(`${API_HOST}/api/v1/jobs/export/${jobId}/stream`);
    source.addEventListener("status", (event) => {
      if (isClosed) return;
      try {
        receiveStatus(JSON.parse((event as MessageEvent<string>).data) as ExportJobStatusResponse);
      } catch (error) {
        schedulePoll(`Live status data could not be read (${String(error)}); switching to job-status checks.`);
      }
    });
    source.addEventListener("error", (event) => {
      if (isClosed) return;
      const data = (event as MessageEvent<string>).data;
      if (typeof data === "string" && data.length > 0) {
        terminalError(`Export job stopped: ${terminalEventMessage(data, "The server rejected the status stream.")}`);
        return;
      }
      schedulePoll("Live updates disconnected. Checking the export job status directly…");
    });
  } catch (error) {
    schedulePoll(`Live updates could not start (${String(error)}). Checking the export job status directly…`);
  }

  return () => {
    close();
  };
}

export async function uploadEditorAsset(
  file: Blob,
  fileName: string,
  onProgress?: (progressPercentage: number) => void,
  signal?: AbortSignal
): Promise<EditorAssetUploadResponse> {
  requireApiConfiguration();
  return new Promise((resolve, reject) => {
    const form = new FormData();
    form.append("file", file, fileName);
    const request = new XMLHttpRequest();
    let settled = false;
    const cleanup = () => signal?.removeEventListener("abort", abortRequest);
    const fail = (error: Error) => {
      if (settled) return;
      settled = true;
      cleanup();
      reject(error);
    };
    const abortRequest = () => request.abort();
    request.open("POST", `${API_HOST}/api/v1/editor/assets`);
    request.timeout = 10 * 60 * 1000;
    request.ontimeout = () => fail(new Error(`Uploading ${fileName} timed out after 10 minutes. Retry the export when the connection is stable.`));
    request.upload.onprogress = (event) => {
      if (event.lengthComputable) onProgress?.(Math.min(100, (event.loaded / event.total) * 100));
    };
    request.onerror = () => fail(new Error("Could not connect to the media upload service. Check backend health and CORS settings."));
    request.onabort = () => fail(new Error(signal?.aborted ? "Media upload was cancelled." : "Media upload was interrupted."));
    request.onload = () => {
      if (settled) return;
      let payload: EditorAssetUploadResponse | { detail?: string };
      try {
        payload = JSON.parse(request.responseText) as EditorAssetUploadResponse | { detail?: string };
      } catch {
        fail(new Error(`Media upload returned an invalid response (HTTP ${request.status}).`));
        return;
      }
      if (request.status < 200 || request.status >= 300) {
        fail(new ApiResponseError("detail" in payload && payload.detail ? payload.detail : `Media upload failed (HTTP ${request.status}).`, request.status));
        return;
      }
      settled = true;
      cleanup();
      onProgress?.(100);
      resolve(payload as EditorAssetUploadResponse);
    };
    if (signal?.aborted) {
      fail(new Error("Media upload was cancelled."));
      return;
    }
    signal?.addEventListener("abort", abortRequest, { once: true });
    request.send(form);
  });
}

export async function readEditorAssetBlob(sourceUrl: string, signal?: AbortSignal): Promise<Blob> {
  requireApiConfiguration();
  const response = await fetchBounded(sourceUrl, { method: "GET" }, 30_000,
    "Reading the local media file timed out. Re-import the file and retry.", signal);
  if (!response.ok) throw new Error(`Could not read the local media file (HTTP ${response.status}).`);
  return response.blob();
}

export async function submitEditorExport(input: EditorExportRequest, signal?: AbortSignal): Promise<{ job_id: string; status_url: string }> {
  requireApiConfiguration();
  const response = await fetchBounded(`${API_HOST}/api/v1/editor/export`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(input),
  }, 120_000, "The editor export request timed out after 2 minutes. The service may be waking up; check status before submitting again.", signal);
  await throwIfNotOk(response);
  return response.json();
}

export async function getEditorExportJob(jobId: string, signal?: AbortSignal): Promise<EditorExportJobStatusResponse> {
  requireApiConfiguration();
  const response = await fetchBounded(`${API_HOST}/api/v1/jobs/${encodeURIComponent(jobId)}`, { method: "GET" }, 20_000,
    "The editor export status request timed out.", signal);
  await throwIfNotOk(response);
  return response.json();
}

export async function cancelEditorExport(jobId: string, signal?: AbortSignal): Promise<EditorExportJobStatusResponse> {
  requireApiConfiguration();
  const response = await fetchBounded(`${API_HOST}/api/v1/jobs/${encodeURIComponent(jobId)}/cancel`, { method: "POST" }, 30_000,
    "The export cancellation request timed out. Check job status before retrying.", signal);
  await throwIfNotOk(response);
  return response.json();
}

export function editorExportDownloadUrl(jobId: string): string {
  return `${API_HOST}/api/v1/jobs/${encodeURIComponent(jobId)}/download`;
}
