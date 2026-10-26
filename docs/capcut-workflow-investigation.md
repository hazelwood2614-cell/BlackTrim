# CapCut controlled-workflow investigation

Workflow under study: **Import video → place on timeline → trim → preview → export.**

Method: read-only inspection of CapCut's own on-disk artifacts on this machine (draft project
files, shipped configuration, shipped binaries), plus one targeted REA inspection of a shipped
binary, plus third-party documentation where the UI itself was out of reach. Every claim is
labelled **observed**, **inferred**, or **unknown**.

## 0. What I did NOT do — stated up front

- **I did not operate the CapCut UI.** No screenshots or GUI interactions were performed, and I
  claim no visual observations. This session has no native-window automation tool attached, and
  driving a signed-in commercial editor would write to the user's own projects and cache — a
  modification this mission explicitly forbids without approval.
- I did not run, install, update, patch or repackage CapCut, and I touched nothing inside its
  install directory (read/list only).
- I did not extract proprietary code, assets, credentials, DRM or subscription features. The one
  REA analysis was an inventory of a shipped binary, executed without running it.

Consequence: everything below about CapCut's *behaviour* is either observed in its persisted
project data, observed in its own configuration, or explicitly labelled inferred/documentary.

## 1. Target identity (digests observed on this machine)

| Artifact | Bytes | sha256 |
|---|---|---|
| `…\Apps\9.2.0.3931\CapCut.exe` | 89,904 | `93bab62ca35ea354a0400b2f160398f005e35b8732e2c21dfc5da96bf8cef9ca` |
| `…\Apps\9.2.0.3931\ffmpeg.exe` (wrapper) | 472,880 | `f8b744cd92ffe8ffecef1416c03b3411a01dff50caaeb71ee8f2fb6cce968c2b` |
| `…\Apps\9.2.0.3931\ffmpeg.dll` (wrapper) | 468,784 | `57ee145d58b6e3b5f827d7f539e500632ccbdf5e8da7ff5c752207bdcaedc2f1` |
| `…\Apps\9.2.0.3931\avcodec-61.dll` | 19,722,032 | `dab58183211fec0cfdd4a896093da75eb9a66775c3a90fba8d4061106b34a595` |
| `…\Apps\9.2.0.3931\avformat-61.dll` | 3,366,192 | `3b1fc1a9f7183d143022bc754597b339092c8d4e96d4380eb057fc5a2f8e2121` |
| Draft `0614\draft_content.json` | 15,145 | `c96c76bf4d697e37b0a9003ace839ebd9872b44024be085f276f7c18b3df38c0` |
| Draft `0615\draft_content.json` | 21,573 | `220f269dfea174f711ec62797a81be1e87c55a0638fdef73cc5d7c1a39157472` |
| Draft `0812\draft_content.json` | 51,099 | `4ed42704fea55c010e0755b4cb2d055e5e3b1dab00e3ed849c31aa3ec4463240` |
| Draft `1024 (2)\draft_content.json` (empty) | 4,133 | `51f90abc80ac55fa5ba70666e342d7348a9856165145842b08c8bb3aedd7c3b7` |

REA Evidence for the launcher: `ev_7cfc4d980b41f740e1c21458fd659580326a7e79546bc1c07b722735d7ba44a0`
(authority `shipped-artifact`; provider `rea-workflow` → Ghidra 12.1.4; 8 segments, 323 procedures,
226 strings). The command was `rea analyze <path>` — a read-only import/inventory. The artifact
was not executed.

## 2. Application architecture — observed

- Installed version **9.2.0.3931**; six builds retained side by side (7.3.0.2974 … 9.2.0.3931);
  the active one is selected through `Apps\ProductInfo.xml` (`full_appver=9.2.0.3931`).
- **Qt 6 Quick/QML application**, not Electron: the install carries `Qt6Core/Quick/Qml/Widgets`,
  `QtQml`, `QtQuick`, `FusionUI.dll`, plus a WebView layer (`PlatinumWebView.dll`,
  `CefCreator.dll`) for embedded panels. 203 files, 1.6 GB.
- Editor core: `VECreator.dll` (255 MB, image 0x140000000 per REA's segment map of the sibling
  launcher) and a config surface named `vesdk.ini` / `ve_ab_conf.ini` — a video-editing SDK with
  its own renderer, decoder pool and parallel export.
- Small binaries (`CapCut.exe`, `CapCutService.exe`, `VEDetector.exe`, `VEConfig.dll`) contain no
  literal reference to FFmpeg, so the FFmpeg dependency is not in the launcher.

## 3. Media stack — observed, and important for us

`ffmpeg.exe` (472 KB) and `ffmpeg.dll` (468 KB) are far too small to be FFmpeg builds: they are
thin wrappers. Their import tables name the real libraries:

```
avcodec-61.dll  avdevice-61.dll  avfilter-10.dll  avformat-61.dll
avutil-59.dll   swresample-5.dll swscale-8.dll    (+ libvecrptor.dll, its own reporter)
```

Soname majors `avcodec 61 / avformat 61 / avutil 59 / swscale 8 / swresample 5` map to the
**FFmpeg 7.x** generation. Those libraries are present in the install (table above; `avcodec-61.dll`
is a full 19.7 MB build).

**Consequence for our prototype:** driving FFmpeg for import analysis and export is not an
arbitrary choice, it is the same library family the reference application uses. Our toolchain
ships FFmpeg **9.0.2**, which is a different major version — recorded as a documented deviation
in `docs/parity.md`, since codec behaviour can differ between majors.

## 4. Timeline data model — observed (this is the core of the workflow)

`draft_content.json` is the project file. `draft_meta_info.json` sits beside it (names, folders,
timestamps). Observed shape:

- `version: 360000`, `new_version` tracks the app build (`161.0.0`, `171.0.0`, `173.0.0` seen).
- Project frame rate `fps: 30.0`; `canvas_config: {ratio: "original", width: 1920, height: 1080}`.
- `tracks[]` — one per timeline lane — each `{type: "video"|"text", segments: [...]}`.
- `materials.videos[]` — one entry **per timeline segment**, each with the source `path`, its full
  `duration`, and `video_material_info` (source width/height/fps/rotate). Two segments cut from one
  file appear as **two** material entries with the same `path`.
- Every segment carries two time ranges, **both in microseconds**:
  - `source_timerange` = `{start, duration}` — the window used inside the source media. This *is*
    the trim.
  - `target_timerange` = `{start, duration}` — where it sits on the timeline.
- Each segment references a `speeds` material (`speed: 1.0`), plus 6–7 `extra_material_refs`
  (canvas/volume/speed/… helpers) and a `render_index` for lane ordering.
- `config.export_range` is `null` in every draft inspected, i.e. export defaults to the whole
  timeline rather than a sub-range.

### Trim semantics, worked out from real drafts

| Draft | Observed segments | What it shows |
|---|---|---|
| `0614` | same source twice: source `0 + 2341566666 µs`, then source `2391800000 + 1685733333 µs`; targets `0`, `2341566666` | A split: the second segment **starts 50.23 s into the source** (a trim) while its timeline start equals the first segment's end. Trim = source in-point; the timeline stays contiguous. |
| `0615` | three segments from one source: source starts `0`, `103866666`, `166866666`; targets `0`, `3766666`, `39266666` | Target starts are exactly the running sum of previous durations (3766666 + 35500000 = 39266666 µs). Confirms: **source window is independent of timeline placement**, and timeline placement is contiguous. |
| `0812` | five video segments, source starts `86166666`, `91133333`, `4443700000`, `4601900000`, `4631500000`; tail durations `158.2 ms`, `29.6 ms`, `5.17 ms`; plus a `text` track | Sub-second, **frame-scale trims** (5.17 ms ≈ 0.16 of a 33.3 ms frame). Ranges are stored as arbitrary microseconds, not snapped to frame multiples. |

**Conclusions, labelled:**

- The timeline unit is **microseconds**, and a trim is stored as a **source in-point plus
  duration**, independent of where the clip sits on the timeline (observed, three drafts).
- Segment ranges are **not quantised to the project frame rate in the project file** (observed in
  `0812`); frame quantisation therefore happens at render/export time, not at edit time
  (inferred — no render pass was observed).
- Track `type` values observed: `video`, `text`. No audio track appears in these drafts because the
  clips carry their own audio inside the video material (inferred from the empty `materials.audios`).

## 5. Preview — partly inferred

- Because `target_timerange.start` and `source_timerange.start` are separate fields, the preview
  mapping for a single-segment timeline is *source_position = source_in + (timeline_time −
  target_start)*, clamped to the segment (inferred from the data model; not observed on screen).
- CapCut's playback config (`ve_ab_conf.ini`, observed values) shows a decoder/seek-oriented
  pipeline: `decoder_pool=0`, `enable_new_algorithm_system_node_parallel=true`,
  `ve_enable_seek_delta_opt=true`, `ve_enable_sequenceReader_high_speed_opt=true`,
  `ve_enable_drop_frame_opt=true`, plus `MaxDropFrameCount=2` — i.e. it accepts **dropped frames
  under load instead of falling behind** rather than slowing playback (inferred from those keys).
- Preview resolution/quality settings for the viewer were **not** located on disk (unknown).

## 6. Export — documented defaults, plus local configuration

What the export panel exposes is third-party documented, not observed by me. Multiple guides agree
on the option set: container MP4 (MOV optional), codec H.264 (H.265/AV1 optional), resolution
480p/720p/1080p/2K/4K with "Recommended" as the default choice, frame rate 24/25/30/50/60 with the
project frame rate as default, and bitrate "Recommended" by default — see
<https://www.miracamp.com/learn/capcut/how-to-export-high-quality-videos> and
<https://capcutguide.com/capcut-export-settings/> (documentary evidence, not observed).

What I *did* observe locally:

- `Config\Export.ini` holds only a user preference flag (`userFirstVideoEnhanceExport=false`).
- `Config\vesdk.ini` — export-side keys: `encoder=auto`, `enable_video_memory_encode=1`,
  `export_gop_size=0`, `export_rc_mode=0`, `enable_encode_opt=63`,
  `enable_export_ST2086_metadata=1`, `open_parellel_export=0`, `disable_multi_gpu_core_encode=0`.
- `Config\Modules\export_service.ini` — export runs **out of process**
  (`mojo_export.export_switch=out_of_process`) with a **crash retry that falls back to software
  encoding** (`export_crash_retry_software_switch=1`), pre-flight resource gates
  (`check_export_memory_total=7900`, `check_export_memory_free=2000`, GPU equivalents 3900/2000 MB)
  and block timeouts (5000 ms / toast 30000 ms).
- `Config\EnvDetect.json` — per-GPU capability overrides; on this machine both adapters
  (NVIDIA `10de_25a2` driver 32.0.16.1742, Intel `8086_46a6` driver 32.0.101.7092) have
  accelerated H.264 encode enabled and no disabled decode/render paths.

## 7. The controlled workflow, restated for a 5 s → 12 s trim of our test clip

| Step | Input | Observable/derived result |
|---|---|---|
| Import | `media/test_20s.mp4` — 20.000 s, 1280×720, 30 fps, 600 video frames, AAC mono 48 kHz | Material gains a `videos[]` entry with `path`, `duration=20000000 µs`, source `video_material_info` |
| Place on timeline | segment with `target_timerange={0, 20000000}` | Contiguous timeline, `render_index 0` |
| Trim | set `source_timerange={5000000, 7000000}` | Source in-point 5.000 s, 7.000 s long; timeline start unchanged |
| Preview | scrub to timeline 0 s / 3 s / 7 s | Shows source at 5.000 / 8.000 / 12.000 s |
| Export | whole timeline | Expected output **≈7.000 s**, **1280×720**, one H.264 video stream (30 fps) + one AAC audio stream. Bitrate/resolution would follow the panel defaults (documented, not observed) |

## 8. Error conditions

- Observed in configuration: export memory gates and timeouts, out-of-process export, and a
  software-encode retry after an encoder crash.
- Inferred, not observed: an unsupported-source import error; an export failure surfaced in the UI
  after the retry path is exhausted; GPU-driver-driven encode fallbacks (the `GpuBugListCheck`
  table exists precisely to disable specific accelerated paths per driver).
- **No failure was reproduced**, because the UI was not driven. Our prototype's own error paths
  are exercised in Phase 4 instead, and that is what gets reported.

## 9. Unknowns (carried forward, not invented)

1. Export defaults as CapCut actually applies them (bitrate value, GOP, whether the trim boundary
   is frame-accurate or keyframe-snapped at render) — the panel is documented, the encoder
   behaviour was not observed.
2. Whether CapCut re-encodes on export or attempts stream copy for simple trims.
3. Preview viewer resolution/quality settings.
4. Whether `source_timerange` values are snapped at render time to frame boundaries (the project
   file does not snap them).
5. Any behaviour of cloud/DRM/subscription features — deliberately out of scope.

## 10. REA usage in this phase

One targeted inspection was run, for a specific uncertainty: whether the script name "ffmpeg" in
the install corresponds to a real media pipeline. REA's read-only inventory of `CapCut.exe`
established the artifact identity and its section map
(`ev_7cfc4d980b41f740e1c21458fd659580326a7e79546bc1c07b722735d7ba44a0`), and the import-table
reads answered the rest. REA was **not** used to decompile application logic — the mission's
scope did not need it, and the workflow questions were answered by the persisted project data.
