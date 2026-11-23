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
    description: "Review scene order and refine the timing of each narration segment.",
    steps: [
      {
        heading: "Read the scene timeline",
        body: "The timeline presents generated scene markers in narration order. The scene cards underneath provide the detailed controls for each block.",
      },
      {
        heading: "Trim a scene",
        body: "On a scene card, use Trim In and Trim Out sliders or the 200 ms buttons to adjust the active source range. The timeline overlay reflects trimmed regions.",
        details: ["Use Reset to clear an individual trim."],
      },
      {
        heading: "Know the current editing limits",
        body: "This browser workspace currently keeps scenes in narration order and does not expose split, multi-clip selection, or drag-to-rearrange controls. Use the available trim and speed controls to refine each scene.",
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
        body: "Per-clip gain, stereo pan, and fade handles are not currently exposed in this browser editor, so this view cannot adjust those values yet.",
      },
      {
        heading: "Choose output settings",
        body: "In the export toolbar, select a resolution and frame rate that fit your intended delivery format.",
        details: ["The current choices include 720p, 1080p, and 4K, with 24, 30, and 60 fps options."],
      },
      {
        heading: "Start and retrieve the render",
        body: "Choose Export Video and follow the status panel while the server renders. When the job completes, use Download Rendered Video to retrieve the result.",
      },
    ],
  },
];
