#!/usr/bin/env bash
# cap-probe.sh - one bounded Desktop Duplication capture, no pipes that a lingering ffmpeg can hold open.
#
# Why this exists: wdc capture launches ffmpeg. If ffmpeg cannot get a frame it waits forever, keeps
# the duplication session open, and every later capture fails with "Too many open duplication sessions".
# Piping the output through head/tail also never returns, because the orphan still owns the pipe.
#
# So: redirect to a file, wait at most N seconds, kill the capture's own children, then report.

set -u

out="${1:-/tmp/cap-probe.png}"
wait_s="${2:-15}"
root="$(cd "$(dirname "$0")/.." && pwd)"
wdc="$root/tools/WindowsDesktopControl/bin/Release/net10.0-windows/wdc.exe"
logfile="$(mktemp)"

# Any ddagrab capture left over from an earlier attempt holds a duplication session: clear it first.
powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='ffmpeg.exe'\" | Where-Object { \$_.CommandLine -like '*ddagrab*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force -ErrorAction SilentlyContinue }" >/dev/null 2>&1

rm -f "$out"
"$wdc" capture --out "$out" --json >"$logfile" 2>&1 &
pid=$!

for _ in $(seq 1 $((wait_s * 5))); do
  if ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 0.2
done

if kill -0 "$pid" 2>/dev/null; then
  echo "HUNG: no frame within ${wait_s}s"
  kill -9 "$pid" 2>/dev/null
  powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='ffmpeg.exe'\" | Where-Object { \$_.CommandLine -like '*ddagrab*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force -ErrorAction SilentlyContinue }" >/dev/null 2>&1
fi

echo "--- wdc output ---"
cat "$logfile"
rm -f "$logfile"
echo "--- png ---"
if [ -f "$out" ]; then
  ls -l "$out" | awk '{print $5" bytes"}'
else
  echo "no file written"
fi
