# Desktop automation — final feasibility report

Date: 2026-10-26
Machine: one display, 1920×1080 physical, 120 DPI (125 % scaling), single interactive session
Tools under test: `wdc` (existing WindowsDesktopControl utility) and `uiaprobe` (Microsoft UI Automation)

## Verdict

**A. Desktop interaction is working reliably, with verified evidence.**

Scope of that claim, precisely:

* Standard Windows applications (Win32 / WinForms) driven through **Microsoft UI Automation**: identify
  a control, focus it, write a value, read it back, invoke a button, close a window — 3/3 automated
  runs, 33/33 steps.
* **Physical mouse input** from the compiled utility into a GPU-rendered canvas: a middle-drag inside
  Blender's 3D viewport orbited the view — verified by before/after captures (SSIM 0.8335, 13.6 % of
  pixels changed).
* **Pixel capture** of the composited desktop through Desktop Duplication (`ffmpeg ddagrab`) at true
  physical resolution.

Not claimed, and not verified: Unity, Blender's own menus, injected text typing, elevated
(administrator) applications, multiple monitors or mixed DPI. See *Limitations*.

## Framework evaluation (one selected)

| Option | Status | Decision |
| --- | --- | --- |
| **Microsoft UI Automation** | First-party Windows accessibility API. Shipped with the installed .NET Windows Desktop runtime — no download, no install. Everything else wraps it. | **Selected for the test.** |
| **FlaUI** | Maintained .NET wrapper over the same UIA2/UIA3 providers, friendlier object model, actively used for WinForms/WPF testing. Requires a NuGet package. | Recommended wrapper **if** we standardise on one; needs approval to add the dependency. |
| **Desktop-control MCP servers** (Windows-MCP, Open Computer Use, Windows 365 for Agents MCP) | All are servers that must be installed/run (Python or Node), and they perform the same screenshot/injection underneath. None is required for this workflow. | Out of scope without approval; not needed to answer the question. |

The test therefore used the one option that needed no installation and is the substrate of the others.

## Environment constraints that were checked

* **Session isolation** — not a blocker. The tools, the WinForms target and Blender all ran in the same
  interactive session and window station; capture and input both reached their targets.
* **Integrity level / UIPI** — not a factor here. The tools, the target, Blender and Explorer all report
  `Medium` integrity; nothing was elevated at any point. (A higher-integrity target would need matching
  elevation, which is untested and would require approval.)
* **Foreground / focus rules** — real but manageable. `SetForegroundWindow` can be refused for a
  background process, so activation is performed with an ALT tap plus `SetWindowPos(HWND_TOP)` and then
  **verified** (`is_foreground`) before any input is sent. This held in 3/3 runs and for Blender.
* **DPI** — this was the actual source of the earlier failures. A DPI-unaware host is told the
  1920×1080 display is 1536×864; any coordinate measured on a physical capture and then fed to such a
  process is wrong by 25 %. Every tool here now calls
  `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` before touching a coordinate, and only physical
  pixels are used (`wdc dpi` → `screen_px 1920x1080`, `dpi 120`, `scale_percent 125`).
* **Security software** — Avast's own UI appeared once in the background during the session
  (`AvastUI`, pid 17236). It did not intercept the tested clicks: the pre-click `WindowFromPoint` check
  reported the intended target. No protection was disabled, excluded or altered.
* **Hit-testing** — before every click the window actually under the point was compared with the
  intended pid; this is what proves a click cannot have gone somewhere else.

## Controlled functional test — disposable WinForms target

Target (`TestApp`, our own code): window **REA Control Target** with `InputBox` (text), `VerifyButton`,
read-only `StatusBox`, read-only `ClickCountBox`. It never closes itself.

Sequence, repeated **three times with fresh launches**, fully automated:

1. launch, 2. verify pid + window handle (Win32 and UIA), 3. capture screen, 4. locate text field via
UIA, 5. write `REA-UIA-1026`, 6. read it back in a separate process, 7. locate button + record counter
before, 8. activate, verify foreground, verify `WindowFromPoint`, physical left-click, 9. bounded
poll for the counter, 10. capture result, 11. `WindowPattern.Close` and confirm the process exited.

Result: **33 of 33 steps passed, 3 of 3 runs, no manual intervention.**

Observed values (identical in all three runs): field `id='InputBox' center=1012,437`; button
`id='VerifyButton' center=791,483`; value round-trip `REA-UIA-1026`; counter `Clicks: 0` → `Clicks: 1`;
status `status: OK matched`; foreground `True`; `WindowFromPoint` pid = target pid; close verified.

Evidence: `evidence/target-test-log.txt`, `evidence/target-test-results.json`,
`evidence/target-run-{1,2,3}/` (full capture + window crop, before and after).

## Blender test — one harmless interaction

`blender.exe --factory-startup` (no startup file, no project, never saved). Window `-9,-9 1938x1038`,
activated and verified foreground; `WindowFromPoint` at the drag origin reported
`GHOST_WindowClass` of the launched pid. Middle-drag `960,458 → 1050,503` in five steps; `SendInput`
returned 1 for every event; captures taken before and after.

Result: **8 of 8 steps passed.** Viewport changed **13.6 %** of sampled pixels (threshold 8) and
**SSIM 0.8335** against the earlier frame (1.0 = identical). The exported before/after crops show the
camera orbit directly: the default cube moves from centre to lower-left, and the grid and axis gizmo
rotate with it.

Measurement note, reported rather than hidden: the first run of this test used a 24-level pixel
threshold and scored 2.6 %, below the 3 % bar, so it was recorded as a failure. That figure is a
limitation of the instrument, not of input: a shaded viewport is mostly flat grey, so an orbit moves
geometry while most background pixels keep their exact value. The same two frames score 13.65 % at
threshold 8 and SSIM 0.8335. The test now uses both measures; the original reading is preserved in
the session log.

What UI Automation can see of Blender: **6 elements** — title bar, system menu bar, System menu item,
Minimize, Restore, Close. Blender's own interface is drawn with OpenGL, so **UIA cannot target Blender
menus or the viewport**; there, mouse coordinates plus pixel verification (or Blender's Python API) are
the only options.

## Capability scorecard

| Capability | Status | Evidence |
| --- | --- | --- |
| Screen capture | VERIFIED | `ddagrab` PNG 1920×1080 = physical screen |
| Window discovery / geometry | VERIFIED | pid, hwnd, class, rect, DPI, integrity in every run |
| Mouse movement | VERIFIED | cursor lands exactly on requested physical pixel |
| Mouse click on a control | VERIFIED | counter 0→1 and status text, 3/3 runs |
| Mouse drag | VERIFIED | Blender orbit, SSIM 0.8335 |
| Window activation / foreground | VERIFIED | `is_foreground` true before input, 4/4 sessions |
| Keyboard shortcuts | VERIFIED | Win+R opened the Run dialog from a clean state |
| UIA read / write / invoke / close | VERIFIED | 33/33 steps, 3/3 runs |
| Blender viewport control | VERIFIED | orbit captured and measured |
| Blender menu control | NOT TESTED | UIA cannot see OpenGL menus; needs a pixel-targeted test |
| Unity editor control | NOT TESTED | instructed to stop after Blender |
| Injected text typing | NOT VERIFIED | test path used UIA `ValuePattern` instead |

## Why the earlier attempts failed

Three harness defects, all fixed, none of them a Windows restriction:

1. A DPI-unaware PowerShell host mixed virtualised (1536×864) and physical (1920×1080) coordinates.
2. `SendInput` structs filled from PowerShell are copied, not referenced, so a zeroed event was sent
   while the call "succeeded" — hence "the API returned 1" with no effect.
3. Clicks and typing were attempted without verifying focus or ownership first, so a failure could not
   be attributed; the Run dialog was also a poor target because it disappears on its own.

The current design removes all three: compiled processes, physical coordinates only, and a verification
step after every action (foreground, `WindowFromPoint`, read-back, bounded polling).

## Limitations and what would close them

* **Unity** — one comparable session on a disposable project (click a menu, drag in the Scene view).
* **Blender menus** — one test clicking `File`, with the menu's physical position measured from a
  capture rather than guessed.
* **Injected typing** — verify against a target with no `ValuePattern` (e.g. a console window).
* **Elevated applications** — cannot be driven from a medium-integrity process; needs approval.
* **Multi-monitor / mixed DPI / display changes** — the tools use virtual-desktop mapping, but only a
  single 1920×1080 @125 % display was exercised.

## Recommendation

1. Use **UI Automation** for standard Windows applications: semantic targeting plus read-back is both
   more reliable and self-verifying compared with pixels.
2. For **Blender and Unity**, prefer their own scripting surfaces for anything batch-like
   (`blender --background --python`, Unity `-executeMethod` / Test Framework) and reserve mouse and
   keyboard injection for genuinely GUI-only steps.
3. Adopt **FlaUI** only if we want a maintained wrapper over UIA; that means adding one NuGet package,
   which needs approval.

## Artifacts

```
C:\Users\hazel\Downloads\REA DESKTOP CONTROL\
  FEASIBILITY.md            this report
  uia-probe\                UI Automation probe (C#, no packages) + source
  TestApp\                  disposable WinForms target + source
  run-target-test.ps1       three-run reliability test
  run-blender-test.ps1      single Blender viewport test
  run-uia-test.ps1          earlier Run-dialog variant (superseded, kept)
  evidence\                 logs, JSON results, before/after captures and crops
```

The video editor project was not modified: its own source, tests and checkpoints are untouched, and no
commit was made. The only change in that repository is the previously created, still-untracked
`tools/WindowsDesktopControl/` utility, which gained structured output for the hit-test fields (and a
`focus` query) so the tests could assert on them — no input-injection behaviour changed.
