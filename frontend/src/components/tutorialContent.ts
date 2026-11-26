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
    description: "Import media, select clips together, and adjust their timing and speed.",
    steps: [
      {
        heading: "Import and place media",
        body: "Use Import media to load local video, image, or audio files. Add an item from the media library to place it at the end of its matching timeline track.",
      },
      {
        heading: "Select and move clips together",
        body: "Click a clip to select it, Ctrl/Cmd-click to toggle clips, or Shift-click to select a range on the same track. Drag a selected clip to move the selection while preserving the clips' relative timing and tracks.",
      },
      {
        heading: "Trim, split, and change speed",
        body: "The inspector edits source trim and timeline position for the primary clip. Split at the playhead to create two clips, or adjust speed from 0.5× to 2×; the visible timeline duration follows the remapped source frames.",
      },
    ],
  },
  {
    id: "audio-levels-export",
    title: "Audio Levels & Export",
    description: "Review available audio controls and render settings before exporting.",
    steps: [
      {
        heading: "Mix each clip",
        body: "Select an audio or video clip and use the inspector to set gain, stereo pan, and fade-in or fade-out duration. Video playback also follows the clip's speed setting, with browser pitch preservation when supported.",
      },
      {
        heading: "Preview your changes",
        body: "Use Play/Pause or scrub the time slider. The monitor and timeline share a frame-based playhead, so speed and fade values update during playback and scrubbing. Image clips have no audio controls.",
      },
      {
        heading: "Render and download an MP4",
        body: "Select Export video, choose the output resolution and frame rate, then start the render. BlackTrim uploads the media used by your timeline to its temporary render workspace and shows upload and FFmpeg progress.",
        details: [
          "Cancel render stops the active FFmpeg job.",
          "When the job completes, choose Download MP4. Local preview files are not sent until you start an export.",
        ],
      },
    ],
  },
];
