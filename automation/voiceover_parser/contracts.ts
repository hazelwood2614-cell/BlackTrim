/**
 * Provider-neutral contracts for the audio-driven assembly core.
 * This file deliberately has no DOM, UI, FFmpeg, or provider-SDK dependency.
 */

export type Milliseconds = number;

export interface TimedSentence {
  start_ms: Milliseconds;
  end_ms: Milliseconds;
  text: string;
  /** Set by an ingestion adapter when the source explicitly requests a scene cut. */
  scene_break?: boolean;
}

export interface TimedWord {
  start_ms: Milliseconds;
  end_ms: Milliseconds;
  text: string;
}

export interface VoiceoverManifest {
  version: 1;
  voiceover_path: string;
  transcript: {
    sentences?: TimedSentence[];
    words?: TimedWord[];
  };
  segmentation?: {
    silence_gap_ms?: Milliseconds;
    max_scene_duration_ms?: Milliseconds;
  };
}

export interface TimelineMarker {
  id: string;
  kind: "scene_start" | "scene_end" | "sentence";
  timestamp_ms: Milliseconds;
  label: string;
  scene_id: string;
}

export interface SceneBlock {
  id: string;
  start_ms: Milliseconds;
  end_ms: Milliseconds;
  text: string;
  sentence_indices: number[];
}

export interface VoiceoverAssemblyDraft {
  schema_version: 1;
  voiceover_path: string;
  scenes: SceneBlock[];
  markers: TimelineMarker[];
}
