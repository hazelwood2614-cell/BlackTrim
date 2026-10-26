# inspect-draft.ps1 — read-only summariser for a CapCut draft_content.json.
# Prints only the fields that describe the timeline model (tracks, segments, trim ranges,
# canvas and export-relevant settings). It never writes to the draft.
param([Parameter(Mandatory = $true)][string]$Path)

$ErrorActionPreference = 'Stop'
$d = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json

Write-Output "FILE            : $Path"
Write-Output ("draft id        : {0}" -f $d.id)
Write-Output ("format version  : {0} / new_version {1}" -f $d.version, $d.new_version)
Write-Output ("name            : '{0}'  duration={1}us  fps={2}" -f $d.name, $d.duration, $d.fps)
Write-Output ("canvas          : ratio={0} {1}x{2}" -f $d.canvas_config.ratio, $d.canvas_config.width, $d.canvas_config.height)
Write-Output ("config.export_range : {0}" -f ($d.config.export_range | ConvertTo-Json -Compress))
Write-Output ("track count     : {0}" -f @($d.tracks).Count)

$mi = 0
foreach ($t in $d.tracks) {
    $mi++
    Write-Output ""
    Write-Output ("-- track #{0}  type={1}  id={2}  segments={3} attribute={4}" -f $mi, $t.type, $t.id, @($t.segments).Count, ($t.attribute -as [int]))
    foreach ($s in $t.segments) {
        $st = $s.source_timerange
        $tt = $s.target_timerange
        Write-Output ("   seg id={0}" -f $s.id)
        Write-Output ("     source_timerange (in point in the source clip): start={0}us duration={1}us" -f $st.start, $st.duration)
        Write-Output ("     target_timerange (position on the timeline)   : start={0}us duration={1}us" -f $tt.start, $tt.duration)
        Write-Output ("     material_id={0}  speed={1}  volume={2}  visible={3}" -f $s.material_id, $s.speed, $s.volume, $s.visible)
        Write-Output ("     render_index={0}  clip/extra refs={1}" -f $s.render_index, (@($s.extra_material_refs).Count))
    }
}

Write-Output ""
Write-Output "== materials =="
foreach ($kind in @('videos', 'audios', 'speeds')) {
    $list = $d.materials.$kind
    if ($null -eq $list) { continue }
    Write-Output ("{0}: {1} entries" -f $kind, @($list).Count)
    foreach ($m in $list) {
        if ($kind -eq 'speeds') {
            Write-Output ("   speed id={0} curve_speed={1} mode={2}" -f $m.id, $m.curve_speed, $m.mode)
        }
        else {
            $p = $m.path
            $dur = $m.duration
            $type = $m.type
            Write-Output ("   id={0}" -f $m.id)
            Write-Output ("     path={0}" -f $p)
            Write-Output ("     duration={0}us  type={1}" -f $dur, $type)
            if ($m.video_material_info) {
                Write-Output ("     source {0}x{1} fps={2} rotate={3}" -f $m.video_material_info.width, $m.video_material_info.height, $m.video_material_info.fps, $m.video_material_info.rotate)
            }
        }
    }
}
