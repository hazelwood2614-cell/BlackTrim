import type { TutorialItem } from "./TutorialDropdown";

export const MAIN_PAGE_TUTORIALS: TutorialItem[] = [
  {
    id: "voiceover-first-cut",
    title: "Voiceover First-Cut Overview",
    description: "Turn narration and a script into a first-pass scene assembly.",
    steps: [
      {
        heading: "Add your narration",
        body: "Choose a WAV or MP3 narration file in the audio upload area. The selected filename and file size appear below the picker.",
        details: ["Use Load Demo Data to try the workflow without preparing your own files."],
      },
      {
        heading: "Enter the matching script",
        body: "Paste the narration text into the script box. Keep the wording close to the spoken audio so scene markers and visual prompts have useful context.",
        details: ["Leave keyword extraction enabled to request scene keywords and visual prompt suggestions."],
      },
      {
        heading: "Create and follow the assembly job",
        body: "Select Submit Parse Job. BlackTrim sends the audio and script to the API, then shows job progress as the narration is processed.",
        details: ["When the job completes, the scene timeline and clip tuning controls appear below."],
      },
    ],
  },
  {
    id: "script-scene-markers",
    title: "Script & Scene Markers",
    description: "Understand how narration segments become timed scenes and visual guidance.",
    steps: [
      {
        heading: "Narration becomes ordered scene blocks",
        body: "The parser divides the script into scene-sized text segments and associates them with positions in the uploaded narration.",
        details: ["Each marker keeps its order and start, end, and duration values."],
      },
      {
        heading: "Review timing and scene text",
        body: "The timeline strip summarizes the generated scenes. The scene cards below show each segment's text and timing for review.",
        details: ["Use the trim controls on a card to adjust its active start or end."],
      },
      {
        heading: "Use keywords and prompts as visual direction",
        body: "When keyword extraction is enabled, each scene can include extracted terms and a suggested visual prompt to guide asset selection or generation.",
        details: ["These suggestions are guidance; they do not automatically create or insert visual assets."],
      },
    ],
  },
];

export const EDITOR_TUTORIALS: TutorialItem[] = [
  {
    id: "timeline-clip-basics",
    title: "Timeline & Clip Basics",
    description: "Import local media, preview it, and make basic timeline edits.",
    steps: [
      {
        heading: "Import and place media",
        body: "Use Import media to load local video, image, or audio files. Add an item from the media library to place it at the end of its matching timeline track.",
      },
      {
        heading: "Preview, trim, and split",
        body: "Select a clip to edit its source trim in/out and timeline position in the inspector. Scrub the ruler or transport bar, then split the selected clip at the playhead.",
      },
      {
        heading: "Move and remove clips",
        body: "Drag a clip along its track or use the inspector's one-second nudge buttons. Delete removes the selected clip; overlapping clips and multi-clip selection are not supported in this phase.",
      },
    ],
  },
  {
    id: "audio-levels-export",
    title: "Audio Levels & Export",
    description: "Review available audio controls and render settings before exporting.",
    steps: [
      {
        heading: "Per-clip audio controls",
        body: "The browser editor can place and preview audio clips, but per-clip gain, stereo pan, and fade controls are not implemented yet.",
      },
      {
        heading: "Preview the edit",
        body: "Use Play/Pause or scrub the time slider. The monitor and timeline share a frame-based playhead, and local files are not uploaded by this editor view.",
      },
      {
        heading: "Export is a later integration step",
        body: "The browser timeline does not export a rendered file yet. Its FFmpeg rendering and download flow will be connected in a later phase.",
      },
    ],
  },
];
