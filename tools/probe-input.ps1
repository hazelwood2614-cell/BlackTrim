# probe-input.ps1 - where is this process, and can it inject input at all?
#
# Prints the window station / desktop the caller is attached to, the foreground window, and the
# result of each cursor/input call with its Win32 error code. That is the difference between
# "the desktop is asleep" (capture is stale but input works) and "we are not on the input desktop"
# (input fails with ERROR_ACCESS_DENIED).

$ErrorActionPreference = 'Continue'

Add-Type -TypeDefinition @'
using System;using System.Text;using System.Runtime.InteropServices;
public class Probe {
 [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
 [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
 [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
 [DllImport("user32.dll", CharSet=CharSet.Unicode)]
 static extern bool GetUserObjectInformationW(IntPtr h, int idx, StringBuilder buf, int len, out int needed);
 [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll", SetLastError=true)] public static extern bool GetCursorPos(out POINT p);
 [DllImport("user32.dll", SetLastError=true)] public static extern bool SetCursorPos(int x, int y);
 [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint f, bool inherit, uint access);
 [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
 [DllImport("user32.dll", SetLastError=true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
 [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
 [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(int id);
 [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
 [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }
 [StructLayout(LayoutKind.Explicit)] public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; }
 [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public INPUTUNION u; }
 [StructLayout(LayoutKind.Sequential)] public struct LII { public int cbSize; public uint dwTime; public IntPtr hwnd; public uint dwFlags; }
 [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LII i);
 [DllImport("kernel32.dll")] static extern uint GetTickCount();

 static string NameOf(IntPtr h) {
   if (h == IntPtr.Zero) return "<null>";
   var sb = new StringBuilder(256); int need;
   return GetUserObjectInformationW(h, 2, sb, 512, out need) ? sb.ToString() : "<err " + Marshal.GetLastWin32Error() + ">";
 }

 public static void Report() {
   Console.WriteLine("window station   : " + NameOf(GetProcessWindowStation()));
   Console.WriteLine("thread desktop   : " + NameOf(GetThreadDesktop(GetCurrentThreadId())));
   IntPtr input = OpenInputDesktop(0, false, 0x0001);
   Console.WriteLine("input desktop    : " + (input == IntPtr.Zero ? "<unavailable err " + Marshal.GetLastWin32Error() + ">" : NameOf(input)));
   if (input != IntPtr.Zero) CloseDesktop(input);
   Console.WriteLine("foreground hwnd  : " + GetForegroundWindow());
   Console.WriteLine("desktop window   : " + GetDesktopWindow());

   var p = new POINT { X = -1, Y = -1 };
   bool ok = GetCursorPos(out p);
   Console.WriteLine("GetCursorPos     : " + ok + " " + p.X + "," + p.Y + " err " + (ok ? 0 : Marshal.GetLastWin32Error()));

   bool set = SetCursorPos(410, 410);
   Console.WriteLine("SetCursorPos     : " + set + " err " + (set ? 0 : Marshal.GetLastWin32Error()));
   p = new POINT { X = -1, Y = -1 };
   ok = GetCursorPos(out p);
   Console.WriteLine("  read back      : " + ok + " " + p.X + "," + p.Y);

   var move = new INPUT[1];
   move[0].type = 0;
   move[0].u.mi.dx = 0;
   move[0].u.mi.dy = 0;
   move[0].u.mi.dwFlags = 0x0001;
   uint sent = SendInput(1, move, Marshal.SizeOf(typeof(INPUT)));
   Console.WriteLine("SendInput MOVE   : " + sent + " err " + (sent == 0 ? Marshal.GetLastWin32Error() : 0));

   var lii = new LII(); lii.cbSize = 16;
   GetLastInputInfo(ref lii);
   Console.WriteLine("idle seconds     : " + ((GetTickCount() - lii.dwTime) / 1000.0).ToString("0.0"));
 }
}
'@

[Probe]::Report()
