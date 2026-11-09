# GUI acceptance for the current WorkspaceForm, using live UI Automation and PrintWindow captures.
param([string]$AppExe = '')

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
$source = Join-Path $root 'media\test_20s.mp4'
$shotDir = Join-Path $root 'docs\gui'; $reportDir = Join-Path $root 'reports'; $logDir = Join-Path $root 'logs'
foreach ($directory in @($shotDir, $reportDir, $logDir)) { New-Item -ItemType Directory -Force -Path $directory | Out-Null }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'; $logPath = Join-Path $logDir "gui-verify-$stamp.log"
$script:steps = @(); $script:lines = New-Object System.Collections.Generic.List[string]
function Log([string]$text) { Write-Host $text; $script:lines.Add($text) }
function Step([string]$id, [string]$action, [string]$observed, [bool]$pass, [string]$note = '') {
    $script:steps += [pscustomobject]@{ id=$id; action=$action; observed=$observed; pass=$pass; note=$note }
    Log ("[{0}] {1}  {2}" -f $(if($pass){'PASS'}else{'FAIL'}),$id,$action); Log ("        observed: {0}" -f $observed)
    if ($note) { Log ("        note    : $note") }
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if (-not ('ReaWorkspaceGuiNative' -as [type])) { Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class ReaWorkspaceGuiNative {
 [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr d, uint f);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
 public const uint BM_CLICK=0x00F5, WM_LBUTTONDOWN=0x0201, WM_LBUTTONUP=0x0202, WM_CLOSE=0x0010;
}
'@ }
$CT_WINDOW=[System.Windows.Automation.ControlType]::Window; $CT_BUTTON=[System.Windows.Automation.ControlType]::Button
$CT_TEXT=[System.Windows.Automation.ControlType]::Text; $CT_PANE=[System.Windows.Automation.ControlType]::Pane
function All($rootElement,$type) { try { $c=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,$type); return @($rootElement.FindAll([System.Windows.Automation.TreeScope]::Descendants,$c)) } catch { return @() } }
function Named($rootElement,$type,[string]$name) { foreach($e in (All $rootElement $type)){if($e.Current.Name -eq $name){return $e}} }
function TextLike($window,[string]$pattern) { foreach($e in (All $window $CT_TEXT)){if($e.Current.Name -like $pattern){return $e}} }
function WaitText($window,[string]$pattern,[int]$timeout=30000) { $until=(Get-Date).AddMilliseconds($timeout); while((Get-Date)-lt $until){$e=TextLike $window $pattern;if($e){return $e};Start-Sleep -Milliseconds 200} }
function WindowForPid([int]$processId,[int]$timeout=30000) {
 $until=(Get-Date).AddMilliseconds($timeout); while((Get-Date)-lt $until){
  $c=New-Object System.Windows.Automation.AndCondition((New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$processId)),(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,$CT_WINDOW)))
  foreach($w in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$c)){if($w.Current.Name -like '*Workspace*'){return $w}}; Start-Sleep -Milliseconds 200
 }
}
function Click($element,[string]$name) { if(-not $element){throw "Button '$name' was not exposed."};$h=[IntPtr]$element.Current.NativeWindowHandle;if($h-eq[IntPtr]::Zero){throw "Button '$name' has no handle."};[void][ReaWorkspaceGuiNative]::PostMessage($h,[ReaWorkspaceGuiNative]::BM_CLICK,[IntPtr]::Zero,[IntPtr]::Zero);Log("  clicked (BM_CLICK): $name");Start-Sleep -Milliseconds 350 }
function TimelineClick($element,[double]$fraction) { if(-not $element){throw 'TIMELINE CANVAS was not exposed.'};$h=[IntPtr]$element.Current.NativeWindowHandle;$r=$element.Current.BoundingRectangle;$x=[int][Math]::Max(1,$r.Width*$fraction);$y=10;$p=[IntPtr](($y-shl 16)-bor($x-band 0xffff));[void][ReaWorkspaceGuiNative]::PostMessage($h,[ReaWorkspaceGuiNative]::WM_LBUTTONDOWN,[IntPtr]1,$p);[void][ReaWorkspaceGuiNative]::PostMessage($h,[ReaWorkspaceGuiNative]::WM_LBUTTONUP,[IntPtr]::Zero,$p);Log("  clicked timeline ruler at {0:P0}" -f $fraction) }
function Shot($window,[string]$name) { $r=$window.Current.BoundingRectangle;$w=[int]$r.Width;$h=[int]$r.Height;if($w-le 0-or$h-le 0){return};$b=New-Object System.Drawing.Bitmap($w,$h);$g=[System.Drawing.Graphics]::FromImage($b);$d=$g.GetHdc();$ok=[ReaWorkspaceGuiNative]::PrintWindow([IntPtr]$window.Current.NativeWindowHandle,$d,2);$g.ReleaseHdc($d);$g.Dispose();if(-not$ok){$b.Dispose();return};$path=Join-Path $shotDir $name;$b.Save($path,[System.Drawing.Imaging.ImageFormat]::Png);$b.Dispose();Log("  captured: $path (${w}x${h})");return $path }

Log '=================================================================='; Log 'Mission 006 - workspace GUI verification'; Log ("started : {0}" -f (Get-Date -Format 's')); Log ("app     : $exe"); Log ("source  : $source"); Log '=================================================================='
if(-not(Test-Path $exe)){throw "Application not found: $exe"};if(-not(Test-Path $source)){throw "Test media not found: $source"}
$proc=$null
try {
 # The separator ensures the media fixture is parsed as media, not a project path.
 $proc=Start-Process -FilePath $exe -ArgumentList @('--workspace','--',('"'+$source+'"')) -PassThru
 $window=WindowForPid $proc.Id;if(-not$window){throw 'The workspace window did not appear.'}
 Step 'G01' 'Workspace appears and is automatable' ("title='{0}' pid={1}" -f $window.Current.Name,$proc.Id) ($window.Current.Name-like '*Workspace*')
 $launch=Shot $window 'gui-01-workspace-launched.png';Step 'G02' 'Workspace launch is captured' ("saved=$launch") ([bool]$launch)
 $imported=WaitText $window 'imported test_20s.mp4*' 45000;$importName=if($imported){$imported.Current.Name}else{'no import status'}
 Step 'G03' 'Fixture media imports into the workspace' $importName ([bool]$imported) 'Completion is read from the live workspace status bar.'
 Step 'G04' 'Imported media reports real dimensions and duration' $importName ([bool]$imported-and$importName-like '*1280x720*'-and$importName-like '*20.000 s*')
 Click (Named $window $CT_BUTTON 'Add to timeline') 'Add to timeline'
 $timelineStatus=WaitText $window 'zoom*1 clip(s)*' 15000;$timelineName=if($timelineStatus){$timelineStatus.Current.Name}else{'no one-clip status'}
 Step 'G05' 'Selected media is placed on the timeline' $timelineName ([bool]$timelineStatus)
 $placed=Shot $window 'gui-02-workspace-timeline.png';Step 'G06' 'Timeline placement is captured' ("saved=$placed") ([bool]$placed)
 $canvas=Named $window $CT_PANE 'TIMELINE CANVAS';$before=TextLike $window '00:00:*';$beforeName=if($before){$before.Current.Name}else{'no timecode'};TimelineClick $canvas 0.50;Start-Sleep -Milliseconds 700;$after=TextLike $window '00:00:*';$afterName=if($after){$after.Current.Name}else{'no timecode'}
 Step 'G07' 'Timeline click updates the live playhead readout' ("before='$beforeName'; after='$afterName'") ([bool]$canvas-and$afterName-ne$beforeName)
 $play=Named $window $CT_BUTTON 'Play';Click $play 'Play';Start-Sleep -Milliseconds 1600;$during=TextLike $window '00:00:*';$duringName=if($during){$during.Current.Name}else{'no timecode'};$pause=Named $window $CT_BUTTON 'Pause';if($pause){Click $pause 'Pause'}
 Step 'G08' 'Playback advances the workspace timecode' ("before='$afterName'; during='$duringName'; pause exposed={0}" -f [bool]$pause) ($duringName-ne$afterName-and[bool]$pause)
 [void][ReaWorkspaceGuiNative]::PostMessage([IntPtr]$window.Current.NativeWindowHandle,[ReaWorkspaceGuiNative]::WM_CLOSE,[IntPtr]::Zero,[IntPtr]::Zero);$closed=$proc.WaitForExit(10000);$ffmpeg=@(Get-Process ffmpeg -ErrorAction SilentlyContinue).Count
 Step 'G09' 'Closing the workspace stops playback cleanly' ("closed=$closed; exit={0}; ffmpeg left=$ffmpeg" -f $(if($closed){$proc.ExitCode}else{'n/a'})) ($closed-and$proc.ExitCode-eq 0-and$ffmpeg-eq 0)
} catch { Step 'G-ABORT' 'Complete workspace GUI acceptance' $_.Exception.Message $false;Log('ABORT: '+$_.Exception.Message) } finally { if($proc-and-not$proc.HasExited){$proc.Kill();[void]$proc.WaitForExit(10000)} }
$passed=@($script:steps|Where-Object pass).Count;$failed=@($script:steps|Where-Object{-not $_.pass}).Count;$result=if($failed-eq 0){'PASS'}else{'FAIL'}
Log '';Log '==================================================================';Log("steps passed : $passed");Log("steps failed : $failed");Log("result       : $result");Log '=================================================================='
[pscustomobject]@{mission='mission006-workspace-gui';generated=(Get-Date).ToString('o');result=$result;passed=$passed;failed=$failed;app=$exe;source=$source;steps=$script:steps}|ConvertTo-Json -Depth 6|Set-Content (Join-Path $reportDir 'gui.json') -Encoding utf8
$script:lines|Set-Content $logPath -Encoding utf8;Log('report : '+(Join-Path $reportDir 'gui.json'));Log("log    : $logPath")
exit $(if($failed-eq 0){0}else{1})
