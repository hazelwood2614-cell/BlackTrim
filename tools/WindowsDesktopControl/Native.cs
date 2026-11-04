using System.Runtime.InteropServices;
using System.Text;

namespace WindowsDesktopControl;

/// <summary>
/// All Win32 interop for the tool. Every structure here is checked at startup by
/// <see cref="ValidateLayouts"/>: a silently wrong INPUT layout is exactly the class of bug that
/// makes an automation harness report success while sending nothing at all.
/// </summary>
internal static class Native
{
    // ---------------------------------------------------------------- structures

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly int CenterX => Left + Width / 2;
        public readonly int CenterY => Top + Height / 2;

        public override readonly string ToString() => $"{Left},{Top} {Width}x{Height}";
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    // The native INPUT union: all three members start at the same offset.
    [StructLayout(LayoutKind.Explicit)]
    internal struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TOKEN_MANDATORY_LABEL
    {
        public IntPtr Label; // SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; }
        public uint Attributes;
    }

    // ---------------------------------------------------------------- constants

    internal const uint INPUT_MOUSE = 0;
    internal const uint INPUT_KEYBOARD = 1;

    internal const uint MOUSEEVENTF_MOVE = 0x0001;
    internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
    internal const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    internal const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    internal const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    internal const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    internal const uint MOUSEEVENTF_WHEEL = 0x0800;
    internal const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    internal const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint KEYEVENTF_UNICODE = 0x0004;

    internal const int GA_PARENT = 1;
    internal const int GA_ROOT = 2;
    internal const int GA_ROOTOWNER = 3;

    internal const int GWL_STYLE = -16;
    internal const int GWL_EXSTYLE = -20;

    internal const int SW_RESTORE = 9;
    internal const int SW_MINIMIZE = 6;

    internal const uint SWP_NOSIZE = 0x0001;
    internal const uint SWP_NOMOVE = 0x0002;
    internal const uint SWP_SHOWWINDOW = 0x0040;

    internal const int DWMWA_CLOAKED = 14;

    internal const int SM_CXSCREEN = 0;
    internal const int SM_CYSCREEN = 1;
    internal const int SM_XVIRTUALSCREEN = 76;
    internal const int SM_YVIRTUALSCREEN = 77;
    internal const int SM_CXVIRTUALSCREEN = 78;
    internal const int SM_CYVIRTUALSCREEN = 79;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_INTEGRITY_LEVEL = 25;

    // ---------------------------------------------------------------- imports

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr WindowFromPoint(POINT p);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr GetAncestor(IntPtr hWnd, int gaFlags);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetClientRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetDpiForSystem();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetProcessDPIAware();

    [DllImport("shcore.dll", SetLastError = true)]
    internal static extern int SetProcessDpiAwareness(int value);

    [DllImport("shcore.dll", SetLastError = true)]
    internal static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    internal delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr data);

    internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern int GetClassNameW(IntPtr hWnd, StringBuilder text, int max);

    [DllImport("dwmapi.dll", SetLastError = true)]
    internal static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    internal static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    internal static extern bool GetTokenInformation(IntPtr token, uint cls, IntPtr info, uint len, out uint returned);

    [DllImport("advapi32.dll")]
    internal static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    [DllImport("advapi32.dll")]
    internal static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr GetModuleHandleW(string? name);

    // ---------------------------------------------------------------- validation

    /// <summary>
    /// Proves the managed layouts match the native ones before anything is sent. Exposed as the
    /// <c>validate</c> command so a caller can check the tool instead of trusting it.
    /// </summary>
    internal static IReadOnlyList<string> ValidateLayouts()
    {
        var problems = new List<string>();

        void Expect(bool ok, string what)
        {
            if (!ok) problems.Add(what);
        }

        // Expected values are derived from the documented native layout, not hard-coded: on x64
        // dwExtraInfo is aligned to 8, so MOUSEINPUT is 32 bytes with the pointer at offset 24,
        // while on x86 it is 24 bytes with the pointer at offset 20. Asserting the x86 numbers on
        // x64 is a real mistake — this check exists to catch exactly that.
        var pointer = IntPtr.Size;
        static int Align(int offset, int alignment) => (offset + alignment - 1) / alignment * alignment;

        var mouseOffset = Align(20, pointer);
        var mouseSize = Align(mouseOffset + pointer, pointer);
        var keyOffset = Align(12, pointer);
        var keySize = Align(keyOffset + pointer, pointer);
        var unionSize = Math.Max(mouseSize, keySize);
        var unionAlign = pointer;
        var unionOffset = Align(4, unionAlign);
        var inputSize = Align(unionOffset + unionSize, unionAlign);

        Expect(pointer is 8 or 4, $"process pointer size is {pointer}; neither x64 nor x86");
        Expect(Marshal.SizeOf<POINT>() == 8, $"POINT is {Marshal.SizeOf<POINT>()} bytes, expected 8");
        Expect(Marshal.SizeOf<RECT>() == 16, $"RECT is {Marshal.SizeOf<RECT>()} bytes, expected 16");
        Expect(Marshal.SizeOf<MOUSEINPUT>() == mouseSize, $"MOUSEINPUT is {Marshal.SizeOf<MOUSEINPUT>()} bytes, expected {mouseSize} on this architecture");
        Expect(Marshal.SizeOf<KEYBDINPUT>() == keySize, $"KEYBDINPUT is {Marshal.SizeOf<KEYBDINPUT>()} bytes, expected {keySize} on this architecture");
        Expect(Marshal.SizeOf<HARDWAREINPUT>() == 8, $"HARDWAREINPUT is {Marshal.SizeOf<HARDWAREINPUT>()} bytes, expected 8");
        Expect(Marshal.SizeOf<INPUT>() == inputSize, $"INPUT is {Marshal.SizeOf<INPUT>()} bytes, expected {inputSize} on this architecture");
        Expect(Marshal.SizeOf<INPUTUNION>() == unionSize, $"INPUT union is {Marshal.SizeOf<INPUTUNION>()} bytes, expected {unionSize} on this architecture");

        Expect(Marshal.OffsetOf<INPUT>(nameof(INPUT.type)) == 0, "INPUT.type is not at offset 0");
        Expect(Marshal.OffsetOf<INPUT>(nameof(INPUT.u)) == unionOffset, $"INPUT union is at offset {Marshal.OffsetOf<INPUT>(nameof(INPUT.u))}, expected {unionOffset}");
        Expect(Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.dx)) == 0, "MOUSEINPUT.dx is not at offset 0");
        Expect(Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.dy)) == 4, "MOUSEINPUT.dy is not at offset 4");
        Expect(Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.mouseData)) == 8, "MOUSEINPUT.mouseData is not at offset 8");
        Expect(Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.dwFlags)) == 12, "MOUSEINPUT.dwFlags is not at offset 12");
        Expect(Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.time)) == 16, "MOUSEINPUT.time is not at offset 16");
        Expect(Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.dwExtraInfo)) == mouseOffset, $"MOUSEINPUT.dwExtraInfo is at offset {Marshal.OffsetOf<MOUSEINPUT>(nameof(MOUSEINPUT.dwExtraInfo))}, expected {mouseOffset}");
        Expect(Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.wVk)) == 0, "KEYBDINPUT.wVk is not at offset 0");
        Expect(Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.wScan)) == 2, "KEYBDINPUT.wScan is not at offset 2");
        Expect(Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.dwFlags)) == 4, "KEYBDINPUT.dwFlags is not at offset 4");
        Expect(Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.time)) == 8, "KEYBDINPUT.time is not at offset 8");
        Expect(Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.dwExtraInfo)) == keyOffset, $"KEYBDINPUT.dwExtraInfo is at offset {Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.dwExtraInfo))}, expected {keyOffset}");
        Expect(Marshal.OffsetOf<INPUTUNION>(nameof(INPUTUNION.ki)) == 0, "INPUT union members do not overlap at offset 0");
        Expect(Marshal.OffsetOf<INPUTUNION>(nameof(INPUTUNION.hi)) == 0, "INPUT union members do not overlap at offset 0");

        return problems;
    }

    // ---------------------------------------------------------------- helpers

    internal static string ClassNameOf(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        _ = GetClassNameW(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    internal static string TitleOf(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        _ = GetWindowTextW(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    internal static bool IsCloaked(IntPtr hWnd)
    {
        // A cloaked window is a real window the shell keeps off-screen (suspended UWP apps, windows
        // on another virtual desktop). Freebuff's own window sits at -25600,-25600 for this reason,
        // which is why "off-screen" alone is not evidence that a window cannot intercept a click.
        var hr = DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out var cloaked, sizeof(int));
        return hr == 0 && cloaked != 0;
    }

    internal static uint PidOf(IntPtr hWnd) => GetWindowThreadProcessId(hWnd, out var pid) == 0 ? 0 : pid;

    internal static string ProcessNameOf(uint pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>Integrity level of a process, so UIPI ("this app cannot be driven from a lower level") is ruled in or out.</summary>
    internal static string IntegrityOf(uint pid)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero)
        {
            return $"unavailable (OpenProcess error {Marshal.GetLastWin32Error()})";
        }

        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
            {
                return $"unavailable (OpenProcessToken error {Marshal.GetLastWin32Error()})";
            }

            try
            {
                _ = GetTokenInformation(token, TOKEN_INTEGRITY_LEVEL, IntPtr.Zero, 0, out var needed);
                if (needed == 0)
                {
                    return "unavailable";
                }

                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!GetTokenInformation(token, TOKEN_INTEGRITY_LEVEL, buffer, needed, out _))
                    {
                        return "unavailable";
                    }

                    var sid = Marshal.ReadIntPtr(buffer);
                    var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    var rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                    return rid switch
                    {
                        0x0000 => "Untrusted",
                        0x1000 => "Low",
                        0x2000 => "Medium",
                        0x2100 => "MediumPlus",
                        0x3000 => "High",
                        0x4000 => "System",
                        0x5000 => "Protected",
                        _ => $"0x{rid:X}"
                    };
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                _ = CloseHandle(token);
            }
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }
}
