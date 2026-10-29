# Desktop control tooling — how to use it

Two verified, compiled tools plus one PowerShell interface. Nothing here is part of the video
editor's source; the tools are independent and are called from scripts only.

| piece | path | what it is |
| --- | --- | --- |
| input + capture | `REA VIDEO EDITOR POC\tools\WindowsDesktopControl\` (source), `bin\Release\net10.0-windows\wdc.exe` | Compiled C#. Physical-pixel mouse/keyboard via `SendInput`, Desktop Duplication capture via ffmpeg `ddagrab`, pixel comparison, window and hit-test queries. |
| UI Automation | `uia-probe\` (source), `bin\Release\net10.0-windows\uiaprobe.exe` | Compiled C# over `System.Windows.Automation` (Microsoft's own UIA — no packages). Reads and acts on controls: value get/set, invoke, focus, close. |
| interface | `DesktopTools.psm1` | Thin functions over both. Every function returns the tool's parsed JSON, always including `ok`. |
| health check | `Test-DesktopControlHealth.ps1` | Eight checks, one pass, disposable target app, no Blender/Unity needed. |
| latency probe | `probe-responsiveness.ps1` | How long a toolbar command takes while the application is busy, measured without the instrument dominating the number. |
| audio device probe | `probe-audio-device.ps1` | Whether this machine renders `waveOut` audio at all, where a `waveOut` call chain fails, and whether a reset zeroes the sample counter. |
| transport probe | `probe-transport.ps1` | The Play button's reported position, the hit-test under it, and the transport/status either side of a click, before and after a resize. |
| playback probe | `probe-playback.ps1` | Two playbacks sampled over time; pair it with `REA_AUDIO_TRACE` to compare the application's own clock with what was read from outside. |
| foreground probe | `probe-foreground.ps1` | Names whatever holds the foreground window over a sample window, so "the dialog lost the foreground" can be attributed. |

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
* **Attach by handle when you can.** A UI Automation *name* search walks every top-level window on
  each call: measured against the editing workspace that is ~6 s per call, against ~0.7 s attached by
  `-Hwnd`. The suites resolve the handle once with `Find-DtwWindow`/`Start-DtwApp` and pass `-Hwnd`
  from then on.
* **Arguments are quoted for you.** `Start-Process -ArgumentList` joins an array with spaces and does
  not quote, so a path containing a space — this repository's own folder — arrived split and the call
  failed on a truncated path. Everything that starts a process goes through `ConvertTo-DtwCommandLine`.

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
| `Save-DtwCapture -Out -Crop -NoCursor -TimeoutMs` | `wdc capture` | `png_size`, `matches_physical_screen`, `ffmpeg_exit`, or `ok=$false` with `error` when no frame arrived |
| `Clear-DtwCaptureOrphans` | — | kills leftover `ddagrab` ffmpeg processes; called automatically when a capture times out |
| `Get-DtwWorkstationState` | — | `locked` and `reason`; run this before any GUI check |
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
| `Start-DtwControlWatch -Title -Hwnd -NamePrefix -TimeoutMs -IntervalMs` | `uiaprobe poll` | arms a watch on one control; returns once it is actually reading it. `ok`, `started_at`, `Process`, `OutputPath`, `ReadyPath` |
| `Wait-DtwControlWatch -Watch -TimeoutMs` | — | the watch's result: `changed`, `changed_at` (UTC), `changed_utc`, `first_value`, `last_value`, `samples`, `interval_ms` |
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
| capture hangs with no output | `Get-DtwWorkstationState`, then hold the pointer still and run `wdc capture --out x.png` by hand | `ddagrab` only delivers a frame while the display is presenting. A sleeping display or a locked workstation gives no frame at all, and the capture used to wait forever. `Save-DtwCapture` now moves the pointer (which wakes a sleeping display), waits at most `-TimeoutMs`, kills the capture and says so |
| every capture fails "Too many open duplication sessions" | `Clear-DtwCaptureOrphans`, or `Get-Process ffmpeg` | one hung capture keeps the duplication session open and starves every later one. Killing the stray ffmpeg restores it; nothing else needs restarting |
| a GUI check fails with everything at once | `Get-DtwWorkstationState` | on a locked workstation the pointer moves and input is accepted — by the lock screen. Every panel, click and counter check then measures the wrong desktop. Unlock first |
| a hit-test finds a foreign window | `Get-DtwWindowAt`, then `Step-DtwActivate` and re-test | another window (an editor, a browser) is on top of the target. The suites stop here on purpose instead of clicking through it, so the failure names the window that got the click |
| a latency figure is far larger than the application could be | time a `Get-DtwControls` call on the same window | if one call costs seconds, the figure is the probe, not the application. Watch a single control instead (`Start-DtwControlWatch`), and check whether the number changes with the polling interval |

## Passing arguments to a launched program

`Start-DtwApp -AppArguments @('--workspace', $path)` puts a literal `--` between the tool's own
options and the program's arguments, so the program's switches are never mistaken for the tool's.
Two harness bugs are recorded here because both silently produced "the app started with no
arguments": `wdc launch` used to swallow `--anything` as one of its own options, and the PowerShell
wrapper appended `--json` *after* the separator, handing it to the launched program instead of
asking the tool for a machine-readable result.

## Measuring how fast an application answers

```powershell
$watch = Start-DtwControlWatch -Hwnd $hwnd -NamePrefix 'zoom' -IntervalMs 25
$sent  = [DateTime]::UtcNow
Invoke-DtwClick -X $x -Y $y -Button left          # resolve the point BEFORE the clock starts
$answer = Wait-DtwControlWatch -Watch $watch
($answer.changed_at - $sent).TotalMilliseconds    # the number to quote
```

Two things make the number meaningful. The instrument costs about a millisecond per sample instead of
re-reading every control (~0.7 s by handle, ~6 s by name), and it is *armed* before the command is
sent — `Start-DtwControlWatch` waits for the ready file rather than sleeping and hoping. It is still
an observer: UI Automation is answered on the application's own UI thread, so a 25 ms watch asks it 40
questions a second. `tools\probe-responsiveness.ps1 -Runs 5 -IntervalMs 25` reports a distribution so
a single reading is not mistaken for a verdict; comparing `-IntervalMs 25` against `-IntervalMs 250`
shows how much of the figure is the instrument.

## When audio does not play

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-audio-device.ps1 -Seconds 1
```

It opens `waveOut`, prepares and writes three 100 ms buffers and polls the position, printing every
return code, and ends with whether the device consumed samples. This separates the two cases that look
identical from the application: a device that accepts buffers and renders nothing, and a call the
application got wrong. `WAVERR_UNPREPARED (34)` on a write is a client-side mistake (an unprepared or
re-prepared `WAVEHDR`), not a dead device; a position that stays at zero with the buffers queued is a
device that is not consuming.

## Watching the playback clock from inside the application

The workspace writes one CSV line per playback tick when `REA_AUDIO_TRACE` names a file:

```powershell
$env:REA_AUDIO_TRACE = 'C:\temp\clock.csv'
```

```
watch_ms,origin_us,target_us,device_position_us,anchor_frames,published,queued,playing,source
56,0,55000,0,0,0,0,False,watch
243,0,104000,104000,4992,0,3,True,audio
```

`source` says which clock the picture followed on that tick (`watch` = the stopwatch, `audio` = the
`waveOut` device position). It settles questions that screenshots cannot: whether playback ran in real
time (compare `target_us` with `watch_ms`), whether the device counter advanced, and whether the
fallback engaged. Off unless the variable is set.

## Profiling the preview

When the preview feels slow, measure it instead of guessing which stage to change. The modes below all
run the shipped code; the numbers in `docs/mission004a.md` came from them.

```powershell
$exe = 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'

# per stage, per output size, cold and cached, plus spawn baseline and hardware decode comparison
& $exe --preview-profile samples\mission4\perf-single-1080p.reatl --frames 12 --report reports\p.json

# playback as the monitor consumes it: fps, dropped, starved, lag, per-frame cost
& $exe --preview-playback samples\mission4\perf-two-layer-1080p.reatl --seconds 4 --size 1920x1080

# how much faster than real time it *could* run (a 1x consumer cannot show more than the frame rate)
& $exe --preview-playback samples\mission4\perf-two-layer-1080p.reatl --seconds 2 --tick-ms 1 --speed 4

# the exact ffmpeg command a playback run builds, for timing it by hand
& $exe --preview-plan samples\mission4\perf-two-layer-1080p.reatl --size 1280x720
```

Reading the numbers:

* `decoder_fps` at 1x tracks the consumer by design — the bounded queue paces the decoder to the screen.
  Only `--speed 4` measures capacity.
* `lag_ms.first_frame` is the start-up skew (the clock starts before the graph produces its first
  frame); `median`/`p95` are steady state. They are separate because adding them together reported a
  96 ms p95 on a run whose steady state was 16 ms.
* `still_compositing` in the performance suite is the per-frame compositor that playback no longer uses;
  it is the before/after reference, not a target.

## Inspecting a click that did nothing

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-transport.ps1 -Resize
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-foreground.ps1 -Seconds 8
```

`probe-transport` prints the reported centre of the transport control, the window under that pixel, and
what the transport and status read before and after a click — at the default size and again after a
drag to 1200x740, which is where a stale position or a missed click shows up. `probe-foreground` names
the process behind the foreground window over time; on this machine that is often `Freebuff Desktop`
while tools are being typed into, and `GameInputSvc` owns a title-less window that becomes foreground on
its own.

## What a read costs, and why it matters

Measured on the workspace window: **0.8–2.0 s attached by handle**, **5.8–6.4 s by window name**. A read
that slow is not just inconvenient — it can outlive the state it was reading. A check that looks for a
`Pause` button while a 12-second playback runs can start before the playback and finish after it, and
report "no 'Pause' control" about a window that was playing the whole time. So:

* attach by handle (`-Hwnd`) wherever the handle is known, and resolve it once per run;
* prefer persistent evidence (the timecode, the status line, a captured frame) over a transient label;
* when a transient state must be caught, report the measurement *before* the next read, so a slow read
  cannot be mistaken for the thing being measured.

## Health check

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\Test-DesktopControlHealth.ps1
```

Runs on the disposable target only (`TestApp`), never on Blender or Unity, and leaves no process
behind. Evidence (screenshots, `health.json`, `health.log`) lands in
`reports\desktop-control\health-<stamp>\`. Exit code 0 means all eight checks passed; exit code 1 with
`BLOCKED: the workstation is locked` means the desktop was never available, so no check ran — unlock
and run it again.

## Where the tools live

Everything above is in the repository under `tools\` and is built from source there:
`tools\DesktopTools.psm1`, `tools\WindowsDesktopControl`, `tools\uia-probe`, `tools\TestApp`,
`tools\Test-DesktopControlHealth.ps1`. Build each C# project once with `dotnet build -c Release`.

`tools\probe-responsiveness.ps1` and `tools\probe-audio-device.ps1` are diagnostics rather than test
suites: they exist so a measurement can be argued about with numbers, and they write nothing outside
`logs\`.

The module is a script, so a shell with the default execution policy refuses to import it:
invoke PowerShell with `-ExecutionPolicy Bypass` (as the test runners do) or import it from a signed
profile.

Unity remains **untested**; nothing in this tooling claims Unity support.
