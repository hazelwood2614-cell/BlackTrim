# probe-foreground.ps1 - who holds the foreground window while we try to hold it.
#
# Windows can hand the foreground to a window nobody is looking at: this machine's GameInput service
# owns a title-less window that becomes foreground on its own. Any suite that types into a dialog must
# know that, because synthesized keystrokes go to whatever holds the foreground, not to the window we
# clicked. This probe activates a target window and then samples the foreground repeatedly, naming the
# process behind it, so "the dialog lost the foreground" can be attributed instead of guessed at.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-foreground.ps1
#          [-Title 'REA Video Trim*'] [-Seconds 10] [-IntervalMs 250]
param(
    [string]$Title = 'REA Video Trim - Workspace',
    [int]$Seconds = 10,
    [int]$IntervalMs = 250
)

$ErrorActionPreference = 'Stop'

Add-Type -Namespace Fg -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
'@

function Describe([IntPtr]$hwnd) {
    if ($hwnd -eq [IntPtr]::Zero) { return 'none' }
    $owningPid = 0
    [void][Fg.Native]::GetWindowThreadProcessId($hwnd, [ref]$owningPid)
    $process = (Get-Process -Id $owningPid -ErrorAction SilentlyContinue).ProcessName
    $title = New-Object System.Text.StringBuilder 512
    [void][Fg.Native]::GetWindowText($hwnd, $title, 512)
    $class = New-Object System.Text.StringBuilder 256
    [void][Fg.Native]::GetClassName($hwnd, $class, 256)
    return ('0x{0:x} pid={1} proc={2} class={3} title={4}' -f $hwnd.ToInt64(), $owningPid, $process, $class.ToString(), $title.ToString())
}

$target = Get-Process | Where-Object { $_.MainWindowTitle -like $Title } | Select-Object -First 1
if (-not $target) {
    Write-Host "no window matching '$Title' is open; sampling the foreground as it is"
}
else {
    [void][Fg.Native]::SetForegroundWindow($target.MainWindowHandle)
    Start-Sleep -Milliseconds 500
    Write-Host ("target  : " + (Describe $target.MainWindowHandle))
}

$samples = @{}
$sequence = New-Object System.Collections.Generic.List[string]
$end = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $end) {
    $hwnd = [Fg.Native]::GetForegroundWindow()
    $text = Describe $hwnd
    $sequence.Add($text)
    if ($samples.ContainsKey($text)) { $samples[$text]++ } else { $samples[$text] = 1 }
    Start-Sleep -Milliseconds $IntervalMs
}

Write-Host ''
Write-Host ('samples ({0} over {1} s, every {2} ms):' -f $sequence.Count, $Seconds, $IntervalMs)
foreach ($entry in $samples.GetEnumerator() | Sort-Object -Property Value -Descending) {
    Write-Host ('  {0,4}x  {1}' -f $entry.Value, $entry.Key)
}

$changes = 0
for ($i = 1; $i -lt $sequence.Count; $i++) { if ($sequence[$i] -ne $sequence[$i - 1]) { $changes++ } }
Write-Host ''
Write-Host ('foreground changes during the window: {0}' -f $changes)
