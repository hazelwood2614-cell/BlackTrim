# probe-audio-device.ps1 - can this machine actually render audio through waveOut?
#
# The preview plays its mix through winmm's waveOut, so when preview audio does not advance the first
# question is whether the device is rendering at all. This probe runs the same call sequence the
# application does - open, prepare three 100 ms buffers, write them, poll the position - and prints every
# return code, so a device that accepts audio and never consumes it is separated from a call the
# application got wrong (WAVERR_UNPREPARED, for example, is a client-side mistake, not a dead device).
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-audio-device.ps1 [-Seconds 1]

param(
    [int]$Seconds = 1,
    [switch]$Reset
)

$ErrorActionPreference = 'Stop'

$source = @'
using System;
using System.Runtime.InteropServices;

public static class WaveOutProbe
{
    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MMTIME
    {
        public uint wType;
        public uint val1;
        public uint val2;
    }

    [DllImport("winmm.dll")] public static extern int waveOutOpen(out IntPtr handle, uint deviceId, ref WAVEFORMATEX format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] public static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] public static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] public static extern int waveOutGetPosition(IntPtr handle, ref MMTIME time, int size);
    [DllImport("winmm.dll")] public static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] public static extern int waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] public static extern int waveOutClose(IntPtr handle);

    public static string Run(int milliseconds)
    {
        return Run(milliseconds, false);
    }

    public static string Run(int milliseconds, bool resetBeforeWrite)
    {
        string log = "";
        WAVEFORMATEX format = new WAVEFORMATEX();
        format.wFormatTag = 1;
        format.nChannels = 2;
        format.nSamplesPerSec = 48000;
        format.nAvgBytesPerSec = 48000 * 4;
        format.nBlockAlign = 4;
        format.wBitsPerSample = 16;
        format.cbSize = 0;

        IntPtr device;
        int opened = waveOutOpen(out device, 0xFFFFFFFF, ref format, IntPtr.Zero, IntPtr.Zero, 0);
        log += "waveOutOpen        rc=" + opened + "\r\n";
        if (opened != 0)
        {
            return log + "the device could not be opened; nothing else can be tested\r\n";
        }

        int headerSize = Marshal.SizeOf(typeof(WAVEHDR));
        int frames = 4800;                  // 100 ms at 48 kHz
        int bytes = frames * 4;             // stereo 16-bit
        log += "WAVEHDR size       " + headerSize + " bytes (48 is expected on x64)\r\n";

        IntPtr[] headers = new IntPtr[3];
        IntPtr[] data = new IntPtr[3];
        byte[] silence = new byte[bytes];

        for (int i = 0; i < 3; i++)
        {
            data[i] = Marshal.AllocHGlobal(bytes);
            headers[i] = Marshal.AllocHGlobal(headerSize);
            for (int b = 0; b < headerSize; b++)
            {
                Marshal.WriteByte(headers[i], b, 0);
            }

            Marshal.Copy(silence, 0, data[i], bytes);
            Marshal.WriteIntPtr(headers[i], 0, data[i]);
            Marshal.WriteInt32(headers[i], 8, bytes);

            int prepared = waveOutPrepareHeader(device, headers[i], headerSize);
            log += "waveOutPrepare[" + i + "]  rc=" + prepared + "  flags=0x" + Marshal.ReadInt32(headers[i], 24).ToString("X") + "\r\n";
        }

        if (resetBeforeWrite)
        {
            // The application resets the device just before it starts writing, so this reproduces that
            // order: a reset marks every queued buffer done and returns the device to its stopped state.
            int reset = waveOutReset(device);
            log += "waveOutReset       rc=" + reset + " (before the writes, as the application does)\r\n";
        }

        for (int i = 0; i < 3; i++)
        {
            int flagsBefore = Marshal.ReadInt32(headers[i], 24);
            Marshal.WriteInt32(headers[i], 24, flagsBefore & ~1);   // clear WHDR_DONE, keep WHDR_PREPARED
            int written = waveOutWrite(device, headers[i], headerSize);
            log += "waveOutWrite[" + i + "]    rc=" + written + "  flags 0x" + flagsBefore.ToString("X") + " -> 0x" + Marshal.ReadInt32(headers[i], 24).ToString("X") + "\r\n";
        }

        int steps = Math.Max(1, milliseconds / 50);
        for (int t = 1; t <= steps; t++)
        {
            System.Threading.Thread.Sleep(50);
            MMTIME time = new MMTIME();
            time.wType = 2;     // TIME_SAMPLES
            int got = waveOutGetPosition(device, ref time, Marshal.SizeOf(typeof(MMTIME)));
            log += "t=" + (t * 50) + " ms  position rc=" + got + "  samples=" + time.val1 +
                   "  (" + Math.Round(time.val1 / 48000.0, 3) + " s)  buffer0 flags=0x" + Marshal.ReadInt32(headers[0], 24).ToString("X") + "\r\n";
        }

        // Does the reset zero the sample counter? The application anchors its playback clock to this
        // counter (anchor frame + device samples), so if the driver keeps counting across a reset, a
        // second playback starts with the whole of the previous one already added to its position -
        // which shows up as a transport that jumps to the end of the sequence when it is played again.
        MMTIME before = new MMTIME();
        before.wType = 2;
        int beforeRc = waveOutGetPosition(device, ref before, Marshal.SizeOf(typeof(MMTIME)));
        int resetRc = waveOutReset(device);
        System.Threading.Thread.Sleep(60);
        MMTIME after = new MMTIME();
        after.wType = 2;
        int afterRc = waveOutGetPosition(device, ref after, Marshal.SizeOf(typeof(MMTIME)));
        log += "--- reset behaviour ---\r\n";
        log += "position before reset rc=" + beforeRc + "  samples=" + before.val1 + "  (" + Math.Round(before.val1 / 48000.0, 3) + " s)\r\n";
        log += "waveOutReset       rc=" + resetRc + "\r\n";
        log += "position after  reset rc=" + afterRc + "  samples=" + after.val1 + "  (" + Math.Round(after.val1 / 48000.0, 3) + " s)\r\n";

        // Play a second round through the same device to see where the counter continues from.
        for (int i = 0; i < 3; i++)
        {
            uint flags = (uint)Marshal.ReadInt32(headers[i], 24);
            Marshal.WriteInt32(headers[i], 24, (int)(flags & ~1u));
            int rewritten = waveOutWrite(device, headers[i], headerSize);
            log += "waveOutWrite[round 2," + i + "] rc=" + rewritten + "\r\n";
        }

        for (int t = 1; t <= 4; t++)
        {
            System.Threading.Thread.Sleep(50);
            MMTIME again = new MMTIME();
            again.wType = 2;
            int got = waveOutGetPosition(device, ref again, Marshal.SizeOf(typeof(MMTIME)));
            log += "round 2 t=" + (t * 50) + " ms  position rc=" + got + "  samples=" + again.val1 +
                   "  (" + Math.Round(again.val1 / 48000.0, 3) + " s)\r\n";
        }

        waveOutReset(device);
        for (int i = 0; i < 3; i++)
        {
            waveOutUnprepareHeader(device, headers[i], headerSize);
            Marshal.FreeHGlobal(headers[i]);
            Marshal.FreeHGlobal(data[i]);
        }

        waveOutClose(device);
        return log + "device closed\r\n";
    }
}
'@

Add-Type -TypeDefinition $source -Language CSharp
$out = [WaveOutProbe]::Run($Seconds * 1000, [bool]$Reset)
Write-Host $out
$last = ($out -split "`r`n" | Where-Object { $_ -match 'samples=(\d+)' } | Select-Object -Last 1)
if ($last -and $last -match 'samples=(\d+)') {
    if ([int]$Matches[1] -gt 0) { Write-Host 'RESULT: the device consumed samples (waveOut renders on this machine)' }
    else { Write-Host 'RESULT: the device accepted the buffers and consumed nothing (no rendering output)' }
}
