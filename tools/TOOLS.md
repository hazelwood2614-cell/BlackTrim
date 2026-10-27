# Desktop control tooling — how to use it

Two verified, compiled tools plus one PowerShell interface. Nothing here is part of the video
editor's source; the tools are independent and are called from scripts only.

| piece | path | what it is |
| --- | --- | --- |
| input + capture | `REA VIDEO EDITOR POC\tools\WindowsDesktopControl\` (source), `bin\Release\net10.0-windows\wdc.exe` | Compiled C#. Physical-pixel mouse/keyboard via `SendInput`, Desktop Duplication capture via ffmpeg `ddagrab`, pixel comparison, window and hit-test queries. |
| UI Automation | `uia-probe\` (source), `bin\Release\net10.0-windows\uiaprobe.exe` | Compiled C# over `System.Windows.Automation` (Microsoft's own UIA — no packages). Reads and acts on controls: value get/set, invoke, focus, close. |
| interface | `DesktopTools.psm1` | Thin functions over both. Every function returns the tool's parsed JSON, always including `ok`. |
| health check | `Test-DesktopControlHealth.ps1` | Eight checks, one pass, disposable target app, no Blender/Unity needed. |

## Ground rules baked into the tools

* **Physical pixels only.** Both tools call `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` at
  startup. On this machine the display is 1920×1080 at 125 %, so a DPI-unaware process would see
  1536×864 and every coordinate would be 25 % off. Screenshots and cursor positions are in the same
  space as the coordinates you pass in.
* **Verification, not assumption.** `move` reads the cursor back (`exact`); `click` refuses to fire
  unless the cursor verified at the target and reports the window under the point
  (`on_top_at_point`); `activate` polls until the window is really foreground; `set` reads the value
  back (`round_trip_matches`); `close` waits until the window is gone.
* **Exit codes.** 0 = the tool's own verification passed, 1 = it failed, 2 = bad command line.
  With `--json` the result is one JSON object on stdout; diagnostics go to stderr.

## Quick start

```powershell
Import-Module 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC\tools\DesktopTools.psm1' -Force

Get-DtwInfo                     # tool paths + present flags; run this first
Get-DtwScreen                   # awareness, physical size, per-monitor DPI

# see and click
Save-DtwCapture -Out C:\temp\shot.png                  # whole desktop
$btn = (Get-DtwControls -Title 'My App').controls | Where-Object automation_id -eq 'Save'
Step-DtwActivate -Title 'My App' | Out-Null
Get-DtwWindowAt -X 400 -Y 300                          # hit-test first
Invoke-DtwClick -X 400 -Y 300 -Button left

# text through UI Automation (the verified path)
Set-DtwControlValue -Title 'My App' -Id 'NameBox' -Text 'hello'
Get-DtwControlValue -Title 'My App' -Id 'StatusBox'

# drag inside a canvas (Blender viewport, timeline, ...)
Invoke-DtwDrag -From '960,458' -To '1050,503' -Button middle -Steps 5
```

## Function reference

| function | tool call | result fields worth checking |
| --- | --- | --- |
| `Get-DtwInfo` | — | `ok`, `WdcPresent`, `UiaPresent` |
| `Get-DtwScreen` | `wdc dpi` | `dpi_awareness_verified` (want `per-monitor`), `screen_px`, `dpi_scale_percent`, `monitors` |
| `Save-DtwCapture -Out -Crop -NoCursor` | `wdc capture` | `png_size`, `matches_physical_screen`, `ffmpeg_exit` |
| `Compare-DtwCapture -Before -After -Crop -Threshold -Step` | `wdc diff` | `changed_percent`, `mean_delta`, `samples` |
| `Get-DtwCursor` | `wdc cursor` | `cursor` ("x,y") |
| `Move-DtwCursor -X -Y` | `wdc move` | `exact`, `cursor_after`, `move_steps` |
| `Invoke-DtwClick -X -Y -Button -Hold` | `wdc click` | `ok`, `on_top_at_point`, `sendinput_complete` |
| `Invoke-DtwDrag -From -To -Button -Steps -Delay` | `wdc drag` | `ok`, `drag_steps`, `cursor_after` |
| `Send-DtwKey -Combo -Vk -Text` | `wdc key` | `ok`, `key_steps` |
| `Find-DtwWindow -Title -Pid -Hwnd` | `wdc find` | `target_hwnd`, `target_pid`, `target_class` |
| `Get-DtwWindow` | `wdc rect` | `target_rect`, `target_dpi`, `is_foreground`, `target_integrity` |
| `Step-DtwActivate` | `wdc activate` | `activated`, `activation_steps` |
| `Get-DtwWindowAt -X -Y` | `wdc at` | `root_pid`, `root_class`, `root_process` |
| `Start-DtwApp -Path -AppArguments -TimeoutMs` | `wdc launch` | `launched_pid`, `target_hwnd`, `window_appeared` |
| `Get-DtwControls -Title -Hwnd` | `uiaprobe controls` | `control_count`, `.controls[]` (`automation_id`, `type`, `value`, `center`, `focused`) |
| `Get-DtwControlValue -Title -Hwnd -Id` | `uiaprobe value` | `value` |
| `Set-DtwControlValue -Title -Hwnd -Id -Text` | `uiaprobe set` | `round_trip_matches`, `value_after` |
| `Invoke-DtwControl -Title -Hwnd -Id` | `uiaprobe invoke` | `invoked` |
| `Close-DtwWindow -Title -Hwnd` | `uiaprobe close` | `closed`, `close_method` |

`-Id` matches a control's UI Automation **AutomationId**, falling back to its accessible name.

Every UI Automation function takes either `-Title` (a name search) or `-Hwnd`. Use the handle for
**owned dialogs**: a Win32 common file dialog (`#32770`) is found by window enumeration but is *not*
listed among UI Automation's root children, so a name search misses it while
`Get-DtwControls -Hwnd 0x…` reads it completely. The usual sequence is `Find-DtwWindow -Title` to get
the handle, then `-Hwnd` for everything else.

## Diagnosing failures

| symptom | check | meaning |
| --- | --- | --- |
| every call fails "tool not found" | `Get-DtwInfo` | build the projects (`dotnet build -c Release` in each folder) |
| click does nothing | `Get-DtwWindowAt` at the same point, `Get-DtwWindow … is_foreground` | something else is on top, or the window is not foreground; activate first, then re-test the point |
| clicks land 25 % away | `Get-DtwScreen.dpi_awareness_verified` | the calling process is not per-monitor aware; use these tools (or the module) rather than a raw host |
| `WindowPattern`/UIA finds no controls | `Get-DtwControls` | the app draws its own UI (OpenGL/DirectX); UIA sees only the window. Use hit-tested coordinates plus pixel comparison, or the app's own scripting API |
| drag has no effect on a 3D/canvas app | `Compare-DtwCapture` before/after over the canvas region | confirm the two captures really differ (SSIM/pixel change); if they do not, the app never received the drag |
| value not readable | `Get-DtwControls` | labels often expose no `ValuePattern`; read a text box instead, or use `value`'s name fallback |
| screenshots look stale | compare two captures a second apart | GDI `BitBlt` returns stale frames on this desktop — `ddagrab` is the instrument of record |

## Passing arguments to a launched program

`Start-DtwApp -AppArguments @('--workspace', $path)` puts a literal `--` between the tool's own
options and the program's arguments, so the program's switches are never mistaken for the tool's.
Two harness bugs are recorded here because both silently produced "the app started with no
arguments": `wdc launch` used to swallow `--anything` as one of its own options, and the PowerShell
wrapper appended `--json` *after* the separator, handing it to the launched program instead of
asking the tool for a machine-readable result.

## Health check

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\Test-DesktopControlHealth.ps1
```

Runs on the disposable target only (`TestApp`), never on Blender or Unity, and leaves no process
behind. Evidence (screenshots, `health.json`, `health.log`) lands in
`reports\desktop-control\health-<stamp>\`. Exit code 0 means all eight checks passed.

## Where the tools live

Everything above is in the repository under `tools\` and is built from source there:
`tools\DesktopTools.psm1`, `tools\WindowsDesktopControl`, `tools\uia-probe`, `tools\TestApp`,
`tools\Test-DesktopControlHealth.ps1`. Build each C# project once with `dotnet build -c Release`.

The module is a script, so a shell with the default execution policy refuses to import it:
invoke PowerShell with `-ExecutionPolicy Bypass` (as the test runners do) or import it from a signed
profile.

Unity remains **untested**; nothing in this tooling claims Unity support.
