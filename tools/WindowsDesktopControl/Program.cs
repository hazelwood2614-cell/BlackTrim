using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsDesktopControl;

/// <summary>
/// A small, compiled Windows desktop-control utility: window discovery, physical-pixel mouse and
/// keyboard input via SendInput, Desktop Duplication capture and pixel comparison.
///
/// Command-line only, no GUI. Exit code 0 means the command's own verification passed, 1 means it
/// failed, 2 means the command line was wrong — so a test script can assert on the exit code
/// instead of scraping text.
/// </summary>
internal static class Program
{
    private static readonly List<(string Key, object? Value)> Facts = [];
    private static bool _json;
    private static bool _verbose;

    private static int Main(string[] args)
    {
        var parsed = new Args(args);
        _json = parsed.Has("json");
        _verbose = parsed.Has("verbose");

        try
        {
            // DPI awareness is set before anything reads a coordinate. Without this the process is
            // DPI-virtualised: Windows would report the 1920x1080 display as 1536x864, and a
            // coordinate measured from a physical capture would be wrong by 25%.
            var awareness = InitializeDpiAwareness();

            var command = parsed.Command ?? "help";
            var code = command.ToLowerInvariant() switch
            {
                "validate" => CmdValidate(),
                "dpi" => CmdDpi(awareness),
                "list" => CmdList(parsed),
                "find" => CmdFind(parsed),
                "rect" => CmdRect(parsed),
                "foreground" => CmdForeground(),
                "focus" => CmdFocus(),
                "activate" => CmdActivate(parsed),
                "children" => CmdChildren(parsed),
                "at" => CmdAt(parsed),
                "cursor" => CmdCursor(),
                "move" => CmdMove(parsed),
                "click" => CmdClick(parsed),
                "drag" => CmdDrag(parsed),
                "key" => CmdKey(parsed),
                "launch" => CmdLaunch(parsed),
                "capture" => CmdCapture(parsed),
                "diff" => CmdDiff(parsed),
                "selftest" => CmdSelfTest(awareness),
                "help" or "--help" or "-h" => CmdHelp(),
                _ => Fail($"unknown command '{command}' (try: wdc help)")
            };

            Emit();
            return code;
        }
        catch (Exception ex)
        {
            Fact("error", ex.Message);
            Fact("ok", false);
            Emit();
            return 2;
        }
    }

    // ------------------------------------------------------------------ output

    private static void Fact(string key, object? value)
    {
        Facts.Add((key, value));
        if (!_json)
        {
            Console.WriteLine($"{key}: {value}");
        }
    }

    private static void Log(string message)
    {
        if (_verbose || !_json)
        {
            Console.Error.WriteLine(message);
        }
    }

    private static int Ok() => Finish(true);

    private static int Fail(string message)
    {
        Fact("error", message);
        return Finish(false);
    }

    private static int Finish(bool ok)
    {
        Fact("ok", ok);
        return ok ? 0 : 1;
    }

    private static void Emit()
    {
        if (!_json)
        {
            return;
        }

        var sb = new StringBuilder("{\n");
        for (var i = 0; i < Facts.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(",\n");
            }

            sb.Append("  ").Append(Quote(Facts[i].Key)).Append(": ").Append(JsonValue(Facts[i].Value));
        }

        sb.Append("\n}");
        Console.WriteLine(sb.ToString());
    }

    private static string JsonValue(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => Quote(s),
        int or long or uint or double or float or decimal => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        IEnumerable<Dictionary<string, object?>> rows => "[\n    " + string.Join(",\n    ", rows.Select(r => "{ " + string.Join(", ", r.Select(kv => Quote(kv.Key) + ": " + JsonValue(kv.Value))) + " }")) + "\n  ]",
        System.Collections.IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(JsonValue)) + "]",
        _ => Quote(value.ToString() ?? string.Empty)
    };

    private static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c < ' ' ? $"\\u{(int)c:X4}" : c.ToString()
            });
        }

        return sb.Append('"').ToString();
    }

    // ------------------------------------------------------------------ DPI

    private const int DpiAwarenessUnaware = 0;
    private const int DpiAwarenessSystem = 1;
    private const int DpiAwarenessPerMonitor = 2;

    private static string InitializeDpiAwareness()
    {
        var method = "none";
        try
        {
            // -4 = DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            if (Native.SetProcessDpiAwarenessContext(new IntPtr(-4)))
            {
                method = "SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)";
            }
            else if (Native.SetProcessDpiAwarenessContext(new IntPtr(-3)))
            {
                method = "SetProcessDpiAwarenessContext(PER_MONITOR_AWARE)";
            }
        }
        catch (EntryPointNotFoundException)
        {
            Log("SetProcessDpiAwarenessContext is unavailable; falling back");
        }

        if (method == "none")
        {
            try
            {
                if (Native.SetProcessDpiAwareness(2) == 0)
                {
                    method = "SetProcessDpiAwareness(PER_MONITOR)";
                }
            }
            catch (DllNotFoundException)
            {
                Log("shcore.dll is unavailable; falling back");
            }
        }

        if (method == "none" && Native.SetProcessDPIAware())
        {
            method = "SetProcessDPIAware()";
        }

        return method;
    }

    private static string VerifiedAwareness()
    {
        try
        {
            var awareness = Native.GetAwarenessFromDpiAwarenessContext(Native.GetThreadDpiAwarenessContext());
            return awareness switch
            {
                DpiAwarenessUnaware => "unaware",
                DpiAwarenessSystem => "system",
                DpiAwarenessPerMonitor => "per-monitor",
                _ => $"unknown({awareness})"
            };
        }
        catch (Exception ex)
        {
            return $"unavailable ({ex.Message})";
        }
    }

    private static int CmdValidate()
    {
        var problems = Native.ValidateLayouts();
        Fact("input_layout_valid", problems.Count == 0);
        Fact("input_struct_size", Marshal.SizeOf<Native.INPUT>());
        Fact("mouseinput_struct_size", Marshal.SizeOf<Native.MOUSEINPUT>());
        Fact("keybdinput_struct_size", Marshal.SizeOf<Native.KEYBDINPUT>());
        Fact("process_bits", IntPtr.Size * 8);
        Fact("pointer_size", IntPtr.Size);
        if (problems.Count > 0)
        {
            foreach (var p in problems)
            {
                Log("layout problem: " + p);
            }

            Fact("layout_problems", string.Join("; ", problems));
            return Finish(false);
        }

        return Finish(true);
    }

    private static int CmdDpi(string awarenessMethod)
    {
        Fact("dpi_awareness_method", awarenessMethod);
        Fact("dpi_awareness_verified", VerifiedAwareness());
        Fact("system_dpi", Native.GetDpiForSystem());
        Fact("dpi_scale_percent", Math.Round(100.0 * Native.GetDpiForSystem() / 96.0, 2));
        Fact("screen_px", $"{Native.GetSystemMetrics(Native.SM_CXSCREEN)}x{Native.GetSystemMetrics(Native.SM_CYSCREEN)}");
        Fact("virtual_desktop", $"{Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN)},{Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN)} " +
                              $"{Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN)}x{Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN)}");

        var monitors = new List<Dictionary<string, object?>>();
        var index = 0;
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hmon, IntPtr _, ref Native.RECT rect, IntPtr _) =>
        {
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            double scale = 0;
            var dpi = 96u;
            try
            {
                if (Native.GetDpiForMonitor(hmon, 0, out var dx, out _) == 0 && dx > 0)
                {
                    dpi = dx;
                    scale = Math.Round(100.0 * dx / 96.0, 2);
                }
            }
            catch (Exception ex)
            {
                Log("GetDpiForMonitor failed: " + ex.Message);
            }

            var work = Native.GetMonitorInfo(hmon, ref info) ? info.rcWork.ToString() : "?";
            monitors.Add(new Dictionary<string, object?>
            {
                ["index"] = index++,
                ["rect"] = rect.ToString(),
                ["work"] = work,
                ["dpi"] = dpi,
                ["scale_percent"] = scale,
                ["primary"] = Native.GetMonitorInfo(hmon, ref info) && (info.dwFlags & 1) != 0
            });
            return true;
        }, IntPtr.Zero);

        Fact("monitor_count", monitors.Count);
        foreach (var m in monitors)
        {
            Fact($"monitor[{m["index"]}]", $"{m["rect"]} dpi={m["dpi"]} scale={m["scale_percent"]}% primary={m["primary"]} work={m["work"]}");
        }

        Fact("monitors", monitors);
        Fact("coordinate_space", "physical pixels of the virtual desktop");
        return Finish(true);
    }

    // ------------------------------------------------------------------ windows

    private sealed record WindowInfo(IntPtr Handle, uint Pid, string Process, string Class, string Title, Native.RECT Rect, bool Visible, bool Cloaked, bool Iconic);

    private static List<WindowInfo> EnumerateTopLevel(IntPtr parent)
    {
        var list = new List<WindowInfo>();
        Native.EnumWindowsProc callback = (IntPtr hwnd, IntPtr _) =>
        {
            if (Native.GetWindowRect(hwnd, out var rect))
            {
                var pid = Native.PidOf(hwnd);
                list.Add(new WindowInfo(
                    hwnd,
                    pid,
                    Native.ProcessNameOf(pid),
                    Native.ClassNameOf(hwnd),
                    Native.TitleOf(hwnd),
                    rect,
                    Native.IsWindowVisible(hwnd),
                    Native.IsCloaked(hwnd),
                    Native.IsIconic(hwnd)));
            }

            return true;
        };

        if (parent == IntPtr.Zero)
        {
            Native.EnumWindows(callback, IntPtr.Zero);
        }
        else
        {
            Native.EnumChildWindows(parent, callback, IntPtr.Zero);
        }

        return list;
    }

    private static int CmdList(Args a)
    {
        var title = a.Opt("title");
        var pid = a.OptLong("pid");
        var all = a.Has("all");

        var rows = new List<Dictionary<string, object?>>();
        var shown = 0;
        foreach (var w in EnumerateTopLevel(IntPtr.Zero))
        {
            if (pid is { } p && w.Pid != (uint)p) { continue; }
            if (title is { } t && !w.Title.Contains(t, StringComparison.OrdinalIgnoreCase)) { continue; }
            if (!all && !(w.Visible && !w.Cloaked && w.Title.Length > 0)) { continue; }

            rows.Add(new Dictionary<string, object?>
            {
                ["hwnd"] = Hwnd(w.Handle),
                ["pid"] = w.Pid,
                ["process"] = w.Process,
                ["class"] = w.Class,
                ["title"] = w.Title,
                ["rect"] = w.Rect.ToString(),
                ["visible"] = w.Visible,
                ["cloaked"] = w.Cloaked,
                ["minimized"] = w.Iconic
            });

            Fact($"win[{shown++}]", $"0x{w.Handle.ToInt64():X16} pid={w.Pid} {w.Process,-18} class='{w.Class}' cloaked={w.Cloaked} " +
                                     $"min={w.Iconic} rect={w.Rect} title='{w.Title}'");
        }

        Fact("count", shown);
        Fact("windows", rows);
        return Finish(shown > 0);
    }

    private static int CmdFind(Args a)
    {
        var w = ResolveTarget(a, out var description);
        Fact("match", description);
        DescribeWindow(w, "target");
        return Finish(w is not null);
    }

    private static WindowInfo? ResolveTarget(Args a, out string description)
    {
        description = string.Empty;
        var all = EnumerateTopLevel(IntPtr.Zero);

        if (a.OptLong("hwnd") is { } hw)
        {
            var handle = new IntPtr(hw);
            if (!Native.IsWindow(handle))
            {
                description = $"hwnd 0x{hw:X} is not a window";
                return null;
            }

            var match = all.FirstOrDefault(x => x.Handle == handle);
            if (match is not null)
            {
                description = $"hwnd 0x{hw:X}";
                return match;
            }

            // A child window would not appear in the top-level enumeration, but it is still usable.
            _ = Native.GetWindowRect(handle, out var rect);
            description = $"hwnd 0x{hw:X} (child window)";
            var pidOfWindow = Native.PidOf(handle);
            return new WindowInfo(handle, pidOfWindow, Native.ProcessNameOf(pidOfWindow), Native.ClassNameOf(handle),
                Native.TitleOf(handle), rect, Native.IsWindowVisible(handle), Native.IsCloaked(handle), Native.IsIconic(handle));
        }

        if (a.OptLong("pid") is { } pid)
        {
            var candidates = all.Where(x => x.Pid == (uint)pid).ToList();
            var pick = candidates.FirstOrDefault(x => x.Visible && !x.Cloaked && x.Title.Length > 0)
                       ?? candidates.OrderByDescending(x => x.Rect.Width * x.Rect.Height).FirstOrDefault();
            description = pick is null ? $"no top-level window for pid {pid} ({candidates.Count} candidates)" : $"pid {pid}";
            return pick;
        }

        if (a.Opt("title") is { } title)
        {
            var candidates = all.Where(x => x.Title.Contains(title, StringComparison.OrdinalIgnoreCase)).ToList();
            var pick = candidates.FirstOrDefault(x => x.Visible && !x.Cloaked && !x.Iconic)
                       ?? candidates.FirstOrDefault(x => x.Visible && !x.Cloaked)
                       ?? candidates.FirstOrDefault();
            description = pick is null ? $"no window title containing '{title}' ({candidates.Count} candidates)" : $"title containing '{title}'";
            return pick;
        }

        if (a.Opt("class") is { } cls)
        {
            var pick = all.FirstOrDefault(x => x.Class.Equals(cls, StringComparison.OrdinalIgnoreCase));
            description = pick is null ? $"no window of class '{cls}'" : $"class '{cls}'";
            return pick;
        }

        throw new ArgumentException("one of --hwnd, --pid, --title or --class is required to select a window");
    }

    private static void DescribeWindow(WindowInfo? w, string prefix)
    {
        if (w is null)
        {
            Fact($"{prefix}_found", false);
            return;
        }

        Fact($"{prefix}_found", true);
        Fact($"{prefix}_hwnd", Hwnd(w.Handle));
        Fact($"{prefix}_pid", w.Pid);
        Fact($"{prefix}_process", w.Process);
        Fact($"{prefix}_class", w.Class);
        Fact($"{prefix}_title", w.Title);
        Fact($"{prefix}_rect", w.Rect.ToString());
        Fact($"{prefix}_visible", w.Visible);
        Fact($"{prefix}_cloaked", w.Cloaked);
        Fact($"{prefix}_minimized", w.Iconic);
        Fact($"{prefix}_integrity", Native.IntegrityOf(w.Pid));
    }

    private static string Hwnd(IntPtr h) => $"0x{h.ToInt64():X16}";

    private static int CmdRect(Args a)
    {
        var w = ResolveTarget(a, out var description) ?? throw new ArgumentException($"window not found ({description})");
        DescribeWindow(w, "target");
        Fact("target_dpi", Native.GetDpiForWindow(w.Handle));
        Fact("target_scale_percent", Math.Round(100.0 * Native.GetDpiForWindow(w.Handle) / 96.0, 2));
        Fact("target_style", $"0x{(uint)Native.GetWindowLong(w.Handle, Native.GWL_STYLE):X8}");
        Fact("target_exstyle", $"0x{(uint)Native.GetWindowLong(w.Handle, Native.GWL_EXSTYLE):X8}");
        Fact("target_enabled", Native.IsWindowEnabled(w.Handle));

        if (Native.GetClientRect(w.Handle, out var client))
        {
            var origin = new Native.POINT { X = client.Left, Y = client.Top };
            _ = Native.ClientToScreen(w.Handle, ref origin);
            Fact("target_client_rect", $"screen {origin.X},{origin.Y} {client.Width}x{client.Height}");
            Fact("target_client_center", $"{origin.X + client.Width / 2},{origin.Y + client.Height / 2}");
        }

        Fact("foreground_hwnd", Hwnd(Native.GetForegroundWindow()));
        Fact("is_foreground", Native.GetForegroundWindow() == w.Handle);
        return Finish(true);
    }

    private static int CmdForeground()
    {
        var h = Native.GetForegroundWindow();
        var w = EnumerateTopLevel(IntPtr.Zero).FirstOrDefault(x => x.Handle == h);
        DescribeWindow(w, "foreground");
        return Finish(w is not null);
    }

    /// <summary>
    /// Reports where keyboard input is actually going: the foreground thread's active window and,
    /// more usefully, its focus window. A hit-test says a point is over a control; only focus proves
    /// a click put the caret there.
    /// </summary>
    private static int CmdFocus()
    {
        var foreground = Native.GetForegroundWindow();
        var thread = Native.GetWindowThreadProcessId(foreground, out var pid);
        Fact("foreground_hwnd", Hwnd(foreground));
        Fact("foreground_thread", thread);
        Fact("foreground_pid", pid);

        var info = new Native.GUITHREADINFO { cbSize = Marshal.SizeOf<Native.GUITHREADINFO>() };
        if (!Native.GetGUIThreadInfo(thread, ref info))
        {
            return Fail($"GetGUIThreadInfo failed (error {Marshal.GetLastWin32Error()})");
        }

        Fact("hwnd_active", Hwnd(info.hwndActive));
        Fact("hwnd_focus", Hwnd(info.hwndFocus));
        Fact("hwnd_capture", Hwnd(info.hwndCapture));
        Fact("hwnd_menu_owner", Hwnd(info.hwndMenuOwner));
        Fact("hwnd_caret", Hwnd(info.hwndCaret));
        Fact("caret_rect", info.rcCaret.ToString());
        Fact("focus_class", Native.ClassNameOf(info.hwndFocus));
        Fact("focus_title", Native.TitleOf(info.hwndFocus));
        Fact("focus_pid", Native.PidOf(info.hwndFocus));
        return Finish(info.hwndFocus != IntPtr.Zero);
    }

    private static int CmdActivate(Args a)
    {
        var w = ResolveTarget(a, out var description) ?? throw new ArgumentException($"window not found ({description})");
        var (ok, steps) = Activate(w.Handle);
        Fact("activation_steps", steps);
        Fact("foreground_hwnd", Hwnd(Native.GetForegroundWindow()));
        Fact("activated", ok);
        return Finish(ok);
    }

    /// <summary>
    /// Raised, then proven foreground. SetForegroundWindow is refused for a process that did not
    /// receive the last input event, so an ALT tap (which Windows treats as user intent) is sent
    /// first. The result is verified with GetForegroundWindow rather than assumed from the call.
    /// </summary>
    private static (bool Ok, List<string> Steps) Activate(IntPtr hwnd)
    {
        var steps = new List<string>();

        if (Native.IsIconic(hwnd))
        {
            steps.Add($"ShowWindow(SW_RESTORE) -> {Native.ShowWindow(hwnd, Native.SW_RESTORE)}");
        }

        SendKeyChord(new ushort[] { 0x12 }, 30, steps, "ALT tap");
        var raised = Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
        steps.Add($"SetWindowPos(HWND_TOP) -> {raised} (error {Marshal.GetLastWin32Error()})");

        var set = Native.SetForegroundWindow(hwnd);
        steps.Add($"SetForegroundWindow -> {set} (error {Marshal.GetLastWin32Error()})");

        for (var i = 0; i < 30; i++)
        {
            if (Native.GetForegroundWindow() == hwnd)
            {
                steps.Add($"getForegroundWindow matched after {(i + 1) * 50} ms");
                return (true, steps);
            }

            Thread.Sleep(50);
        }

        steps.Add("getForegroundWindow never matched");
        return (false, steps);
    }

    private static int CmdChildren(Args a)
    {
        var w = ResolveTarget(a, out var description) ?? throw new ArgumentException($"window not found ({description})");
        var children = EnumerateTopLevel(w.Handle);
        var rows = new List<Dictionary<string, object?>>();
        var index = 0;
        foreach (var c in children)
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["hwnd"] = Hwnd(c.Handle),
                ["class"] = c.Class,
                ["title"] = c.Title,
                ["rect"] = c.Rect.ToString(),
                ["center"] = $"{c.Rect.CenterX},{c.Rect.CenterY}",
                ["visible"] = c.Visible,
                ["enabled"] = Native.IsWindowEnabled(c.Handle)
            });

            Fact($"child[{index++}]", $"0x{c.Handle.ToInt64():X16} class='{c.Class}' text='{c.Title}' rect={c.Rect} center={c.Rect.CenterX},{c.Rect.CenterY} " +
                                     $"visible={c.Visible} enabled={Native.IsWindowEnabled(c.Handle)}");
        }

        Fact("child_count", children.Count);
        Fact("children", rows);
        return Finish(children.Count > 0);
    }

    private static int CmdAt(Args a)
    {
        var (x, y) = a.Point();
        var under = Native.WindowFromPoint(new Native.POINT { X = x, Y = y });
        var root = Native.GetAncestor(under, Native.GA_ROOT);
        var underPid = Native.PidOf(under);
        var rootPid = Native.PidOf(root);
        Fact("point", $"{x},{y}");
        Fact("window_under_point", $"0x{under.ToInt64():X16} class='{Native.ClassNameOf(under)}' title='{Native.TitleOf(under)}' pid={underPid}");
        Fact("under_hwnd", Hwnd(under));
        Fact("under_pid", underPid);
        Fact("under_class", Native.ClassNameOf(under));
        Fact("root_under_point", $"0x{root.ToInt64():X16} class='{Native.ClassNameOf(root)}' title='{Native.TitleOf(root)}' pid={rootPid} " +
                                $"process={Native.ProcessNameOf(rootPid)} integrity={Native.IntegrityOf(rootPid)}");
        Fact("root_hwnd", Hwnd(root));
        Fact("root_pid", rootPid);
        Fact("root_class", Native.ClassNameOf(root));
        Fact("root_process", Native.ProcessNameOf(rootPid));
        Fact("root_integrity", Native.IntegrityOf(rootPid));
        return Finish(under != IntPtr.Zero);
    }

    // ------------------------------------------------------------------ input

    private static int CmdCursor()
    {
        Fact("cursor", CursorText(out var x, out var y));
        Fact("cursor_x", x);
        Fact("cursor_y", y);
        return Finish(true);
    }

    private static string CursorText(out int x, out int y)
    {
        if (!Native.GetCursorPos(out var p))
        {
            x = y = 0;
            return $"unavailable (error {Marshal.GetLastWin32Error()})";
        }

        x = p.X;
        y = p.Y;
        return $"{p.X},{p.Y}";
    }

    private static int CmdMove(Args a)
    {
        var (x, y) = a.Point();
        var (beforeX, beforeY) = (Cursor(), Cursor(vertical: true));
        Fact("cursor_before", $"{beforeX},{beforeY}");

        var result = MoveCursor(x, y);
        Fact("move_steps", result.Steps);
        Fact("cursor_after", result.ActualText);
        Fact("requested", $"{x},{y}");
        Fact("exact", result.Exact);

        if (!result.Exact)
        {
            // SendInput's normalised absolute mapping can land one pixel away on odd geometries;
            // SetCursorPos takes exact physical pixels, so it is used as a verified correction.
            var fixedUp = Native.SetCursorPos(x, y);
            var (ax, ay) = (Cursor(), Cursor(vertical: true));
            Fact("setcursorpos_result", fixedUp);
            Fact("cursor_after_correction", $"{ax},{ay}");
            Fact("exact_after_correction", ax == x && ay == y);
            return Finish(fixedUp && ax == x && ay == y);
        }

        return Finish(true);
    }

    private static int Cursor(bool vertical = false)
    {
        _ = Native.GetCursorPos(out var p);
        return vertical ? p.Y : p.X;
    }

    private sealed record MoveResult(bool Exact, string ActualText, List<string> Steps);

    private static MoveResult MoveCursor(int x, int y)
    {
        var steps = new List<string>();
        var virtualLeft = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        var virtualTop = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        var virtualWidth = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        var virtualHeight = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

        var normalizedX = (int)Math.Round((x - virtualLeft) * 65535.0 / Math.Max(1, virtualWidth - 1));
        var normalizedY = (int)Math.Round((y - virtualTop) * 65535.0 / Math.Max(1, virtualHeight - 1));

        var inputs = new[]
        {
            new Native.INPUT
            {
                type = Native.INPUT_MOUSE,
                u = new Native.INPUTUNION
                {
                    mi = new Native.MOUSEINPUT
                    {
                        dx = normalizedX,
                        dy = normalizedY,
                        dwFlags = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK
                    }
                }
            }
        };

        steps.Add($"SendInput MOVE absolute {x},{y} -> normalised {normalizedX},{normalizedY} (virtual desktop {virtualLeft},{virtualTop} {virtualWidth}x{virtualHeight})");
        var sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        steps.Add($"SendInput returned {sent} (error {Marshal.GetLastWin32Error()})");

        Thread.Sleep(120);
        var actualText = CursorText(out var ax, out var ay);
        return new MoveResult(ax == x && ay == y, actualText, steps);
    }

    private static (uint Down, uint Up) ButtonFlags(string button) => button.ToLowerInvariant() switch
    {
        "left" => (Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP),
        "right" => (Native.MOUSEEVENTF_RIGHTDOWN, Native.MOUSEEVENTF_RIGHTUP),
        "middle" => (Native.MOUSEEVENTF_MIDDLEDOWN, Native.MOUSEEVENTF_MIDDLEUP),
        _ => throw new ArgumentException($"unknown button '{button}' (left, right or middle)")
    };

    private static (int Sent, int Error) SendButton(uint flag, int x, int y)
    {
        var virtualLeft = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        var virtualTop = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        var virtualWidth = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        var virtualHeight = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

        var inputs = new[]
        {
            new Native.INPUT
            {
                type = Native.INPUT_MOUSE,
                u = new Native.INPUTUNION
                {
                    mi = new Native.MOUSEINPUT
                    {
                        dx = (int)Math.Round((x - virtualLeft) * 65535.0 / Math.Max(1, virtualWidth - 1)),
                        dy = (int)Math.Round((y - virtualTop) * 65535.0 / Math.Max(1, virtualHeight - 1)),
                        dwFlags = flag | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK
                    }
                }
            }
        };

        var sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        return ((int)sent, Marshal.GetLastWin32Error());
    }

    private static int CmdClick(Args a)
    {
        var (x, y) = a.Point();
        var button = a.Opt("button") ?? "left";
        var hold = a.Int("hold", 60);
        var (down, up) = ButtonFlags(button);
        var steps = new List<string>();

        var landed = MoveCursor(x, y);
        Fact("move_steps", landed.Steps);
        Fact("cursor_before_press", landed.ActualText);
        if (!landed.Exact)
        {
            return Fail($"refusing to click: the cursor is at {landed.ActualText}, not the requested {x},{y}");
        }

        Fact("on_top_at_point", $"0x{Native.WindowFromPoint(new Native.POINT { X = x, Y = y }).ToInt64():X16} " +
                                $"class='{Native.ClassNameOf(Native.WindowFromPoint(new Native.POINT { X = x, Y = y }))}' " +
                                $"pid={Native.PidOf(Native.WindowFromPoint(new Native.POINT { X = x, Y = y }))}");

        var (downSent, downError) = SendButton(down, x, y);
        steps.Add($"SendInput {button.ToUpperInvariant()}DOWN -> {downSent} (error {downError})");
        Thread.Sleep(hold);
        var (upSent, upError) = SendButton(up, x, y);
        steps.Add($"SendInput {button.ToUpperInvariant()}UP -> {upSent} (error {upError})");

        Fact("click_steps", steps);
        Fact("button", button);
        Fact("point", $"{x},{y}");
        Fact("sendinput_complete", downSent == 1 && upSent == 1);
        return Finish(downSent == 1 && upSent == 1);
    }

    private static int CmdDrag(Args a)
    {
        var button = a.Opt("button") ?? "left";
        var steps = Math.Max(2, a.Int("steps", 6));
        var delay = a.Int("delay", 90);
        var from = a.Pair("from") ?? throw new ArgumentException("--from x,y is required");
        var to = a.Pair("to") ?? throw new ArgumentException("--to x,y is required");
        var (down, up) = ButtonFlags(button);
        var log = new List<string>();

        var start = MoveCursor(from.X, from.Y);
        log.Add($"move to start {from.X},{from.Y} -> cursor {start.ActualText} (exact {start.Exact})");
        if (!start.Exact)
        {
            return Fail($"refusing to drag: the cursor is at {start.ActualText}, not the requested {from.X},{from.Y}");
        }

        var (downSent, downError) = SendButton(down, from.X, from.Y);
        log.Add($"SendInput {button.ToUpperInvariant()}DOWN -> {downSent} (error {downError})");
        Thread.Sleep(delay);

        for (var i = 1; i <= steps; i++)
        {
            var x = from.X + (to.X - from.X) * i / steps;
            var y = from.Y + (to.Y - from.Y) * i / steps;
            var step = MoveCursor(x, y);
            log.Add($"step {i}/{steps} -> {x},{y} landed {step.ActualText}");
            Thread.Sleep(delay);
        }

        var (upSent, upError) = SendButton(up, to.X, to.Y);
        log.Add($"SendInput {button.ToUpperInvariant()}UP -> {upSent} (error {upError})");

        Fact("drag_steps", log);
        Fact("from", $"{from.X},{from.Y}");
        Fact("to", $"{to.X},{to.Y}");
        Fact("cursor_after", CursorText(out _, out _));
        return Finish(downSent == 1 && upSent == 1);
    }

    private static int CmdKey(Args a)
    {
        var steps = new List<string>();

        if (a.Opt("text") is { } text)
        {
            foreach (var ch in text)
            {
                var inputs = new[]
                {
                    new Native.INPUT { type = Native.INPUT_KEYBOARD, u = new Native.INPUTUNION { ki = new Native.KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = Native.KEYEVENTF_UNICODE } } },
                    new Native.INPUT { type = Native.INPUT_KEYBOARD, u = new Native.INPUTUNION { ki = new Native.KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP } } }
                };
                var sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
                steps.Add($"UNICODE U+{(int)ch:X4} -> {sent} (error {Marshal.GetLastWin32Error()})");
                Thread.Sleep(25);
            }

            Fact("text", text);
            Fact("key_steps", steps);
            return Finish(true);
        }

        if (a.Opt("combo") is { } combo)
        {
            var keys = combo.Split('+', StringSplitOptions.RemoveEmptyEntries)
                .Select(ParseKeyspec)
                .ToList();
            SendKeyChord(keys, a.Int("hold", 40), steps, "combo " + combo);
            Fact("combo", combo);
            Fact("key_steps", steps);
            return Finish(true);
        }

        if (a.Opt("vk") is { } vkText)
        {
            var vk = ParseKeyspec(vkText);
            SendKeyChord(new[] { vk }, a.Int("hold", 40), steps, "vk " + vkText);
            Fact("vk", $"0x{vk:X2}");
            Fact("key_steps", steps);
            return Finish(true);
        }

        throw new ArgumentException("--vk, --combo or --text is required");
    }

    private static readonly HashSet<ushort> ExtendedKeys =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x6F, 0x90, 0xA3, 0xA5
    ];

    private static void SendKeyChord(IReadOnlyList<ushort> keys, int holdMs, List<string> steps, string label)
    {
        foreach (var k in keys)
        {
            var sent = SendKey(k, up: false, steps);
            steps.Add($"{label}: VK 0x{k:X2} down -> {sent}");
            Thread.Sleep(holdMs);
        }

        for (var i = keys.Count - 1; i >= 0; i--)
        {
            var sent = SendKey(keys[i], up: true, steps);
            steps.Add($"{label}: VK 0x{keys[i]:X2} up -> {sent}");
        }
    }

    private static int SendKey(ushort vk, bool up, List<string> steps)
    {
        var flags = (up ? Native.KEYEVENTF_KEYUP : 0u) | (ExtendedKeys.Contains(vk) ? Native.KEYEVENTF_EXTENDEDKEY : 0u);
        var inputs = new[]
        {
            new Native.INPUT
            {
                type = Native.INPUT_KEYBOARD,
                u = new Native.INPUTUNION { ki = new Native.KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags } }
            }
        };

        var sent = (int)Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        var error = Marshal.GetLastWin32Error();
        if (sent != 1 && _verbose)
        {
            steps.Add($"SendInput(key) returned {sent}, error {error}");
        }

        Thread.Sleep(20);
        return sent;
    }

    private static ushort ParseKeyspec(string spec)
    {
        var s = spec.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ushort.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        // Letters and digits map to their ASCII virtual-key codes (VK 'A' = 0x41, VK '0' = 0x30).
        if (s.Length == 1 && char.IsAsciiLetterOrDigit(s[0]))
        {
            return (ushort)char.ToUpperInvariant(s[0]);
        }

        // F1..F12 are contiguous: VK_F1 = 0x70.
        if (s.Length is 2 or 3 && (s[0] is 'F' or 'f') && int.TryParse(s[1..], out var fn) && fn is >= 1 and <= 12)
        {
            return (ushort)(0x70 + fn - 1);
        }

        return s.ToUpperInvariant() switch
        {
            "ESC" or "ESCAPE" => 0x1B,
            "ENTER" or "RETURN" => 0x0D,
            "TAB" => 0x09,
            "SPACE" => 0x20,
            "ALT" => 0x12,
            "CTRL" or "CONTROL" => 0x11,
            "SHIFT" => 0x10,
            "LWIN" => 0x5B,
            "RWIN" => 0x5C,
            "F4" => 0x73,
            "F5" => 0x74,
            "DEL" or "DELETE" => 0x2E,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            _ => throw new ArgumentException($"unrecognised key spec '{spec}'; use 0xNN or ALT/CTRL/SHIFT/LWIN/ESC/ENTER/TAB/SPACE/F4..")
        };
    }

    // ------------------------------------------------------------------ process launching

    private static int CmdLaunch(Args a)
    {
        var exe = a.Rest.FirstOrDefault() ?? throw new ArgumentException("launch needs an executable path");
        var timeout = a.Int("timeout", 20000);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
        foreach (var arg in a.Rest.Skip(1).Concat(a.Passthrough))
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
        Fact("launched_pid", process.Id);

        var deadline = Environment.TickCount64 + timeout;
        WindowInfo? window = null;
        while (Environment.TickCount64 < deadline)
        {
            window = EnumerateTopLevel(IntPtr.Zero)
                .Where(w => w.Pid == (uint)process.Id && w.Visible && !w.Cloaked && w.Rect.Width > 40 && w.Rect.Height > 40)
                .OrderByDescending(w => w.Rect.Width * w.Rect.Height)
                .FirstOrDefault();
            if (window is not null)
            {
                break;
            }

            Thread.Sleep(150);
        }

        Fact("window_appeared", window is not null);
        DescribeWindow(window, "target");
        return Finish(window is not null);
    }

    // ------------------------------------------------------------------ capture and diff

    private static int CmdCapture(Args a)
    {
        var output = a.Opt("out") ?? throw new ArgumentException("--out <png> is required");
        var ffmpeg = Ffmpeg.Resolve(a.Opt("ffmpeg"));
        var crop = a.Crop();
        var result = Ffmpeg.Capture(ffmpeg, output, crop, !a.Has("no-cursor"));

        Fact("command", result.Command);
        Fact("path", Path.GetFullPath(result.Path));
        Fact("ffmpeg_exit", result.ExitCode);
        Fact("png_size", $"{result.Width}x{result.Height}");
        if (result.StdErr.Length > 0)
        {
            Fact("ffmpeg_stderr", result.StdErr.Trim());
        }

        var physical = $"{Native.GetSystemMetrics(Native.SM_CXSCREEN)}x{Native.GetSystemMetrics(Native.SM_CYSCREEN)}";
        Fact("physical_screen", physical);
        Fact("matches_physical_screen", crop is null && $"{result.Width}x{result.Height}" == physical);

        return Finish(result.ExitCode == 0 && result.Width > 0);
    }

    private static int CmdDiff(Args a)
    {
        var positional = a.Rest.ToList();
        if (positional.Count < 2)
        {
            throw new ArgumentException("diff needs two image paths");
        }

        var ffmpeg = Ffmpeg.Resolve(a.Opt("ffmpeg"));
        var threshold = a.Int("threshold", 24);
        var step = a.Int("step", 1);
        var crop = a.Crop();
        var result = Ffmpeg.Diff(ffmpeg, positional[0], positional[1], crop, threshold, step);

        Fact("image_a", Path.GetFullPath(positional[0]));
        Fact("image_b", Path.GetFullPath(positional[1]));
        Fact("crop", crop is { } c ? $"{c.Left},{c.Top} {c.Width}x{c.Height}" : "full frame");
        Fact("compared_size", $"{result.Width}x{result.Height}");
        Fact("samples", result.Samples);
        Fact("mean_delta", result.MeanDelta);
        Fact("threshold", threshold);
        Fact("changed_percent", result.ChangedPercent);
        Fact("ffmpeg_exit", result.ExitCode);
        Fact("capture_method", "ffmpeg ddagrab (Desktop Duplication); diff decoded from rawvideo luma");
        return Finish(result.ExitCode == 0 && result.Samples > 0);
    }

    // ------------------------------------------------------------------ self test

    private static int CmdSelfTest(string awarenessMethod)
    {
        Fact("dpi_awareness_method", awarenessMethod);
        Fact("dpi_awareness_verified", VerifiedAwareness());
        Fact("physical_screen", $"{Native.GetSystemMetrics(Native.SM_CXSCREEN)}x{Native.GetSystemMetrics(Native.SM_CYSCREEN)}");

        var layoutProblems = Native.ValidateLayouts();
        Fact("input_layout_valid", layoutProblems.Count == 0);
        Fact("layout_problems", layoutProblems.Count == 0 ? "(none)" : string.Join("; ", layoutProblems));

        var target = (X: 400, Y: 400);
        Fact("cursor_at_start", CursorText(out _, out _));

        var first = MoveCursor(target.X, target.Y);
        Fact("move_1_requested", $"{target.X},{target.Y}");
        Fact("move_1_cursor", first.ActualText);
        Fact("move_1_exact", first.Exact);
        Fact("move_1_steps", first.Steps);

        var second = MoveCursor(300, 700);
        Fact("move_2_requested", "300,700");
        Fact("move_2_cursor", second.ActualText);
        Fact("move_2_exact", second.Exact);
        Fact("move_2_steps", second.Steps);

        var restore = MoveCursor(target.X, target.Y);
        Fact("restore_cursor", restore.ActualText);

        var ok = layoutProblems.Count == 0 && first.Exact && second.Exact;
        return Finish(ok);
    }

    private static int CmdHelp()
    {
        Console.WriteLine("""
            wdc - Windows desktop control (physical-pixel coordinates)

            windows   : list [--title S] [--pid N] [--all] | find|rect|activate|children (--hwnd|--pid|--title|--class)
                        foreground | at X Y
            input     : cursor | move X Y | click [--button left|right|middle] [--hold ms] X Y
                        drag [--button B] --from X,Y --to X,Y [--steps N] [--delay ms]
                        key --vk 0xNN | key --combo ALT+0x73 | key --text "string"
            process   : launch EXE [--timeout ms] [-- APP-ARGS...]
                        everything after a bare "--" is handed to the launched program unchanged,
                        so its own switches are not mistaken for ours
            evidence  : capture --out FILE [--crop x,y,w,h] [--no-cursor] [--ffmpeg PATH]
                        diff A B [--crop x,y,w,h] [--threshold N] [--step N]
            checks    : validate | dpi | selftest

            Global: --json (machine-readable result on stdout), --verbose (diagnostics on stderr)
            Exit codes: 0 verification passed, 1 verification failed, 2 bad command line.
            """);
        return Ok();
    }

    // ------------------------------------------------------------------ arguments

    private sealed class Args
    {
        private readonly List<string> _positional = [];
        private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _passthrough = [];

        internal Args(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
            {
                var token = args[i];

                // A bare "--" ends our own options: everything after it belongs to the launched
                // application. Without this, "launch app.exe --workspace <path>" had the switch and
                // its value eaten as an option of this tool and the app started with no arguments.
                if (token == "--")
                {
                    for (var j = i + 1; j < args.Length; j++)
                    {
                        _passthrough.Add(args[j]);
                    }

                    break;
                }

                if (token.StartsWith("--", StringComparison.Ordinal))
                {
                    var eq = token.IndexOf('=');
                    if (eq > 2)
                    {
                        _options[token[2..eq]] = token[(eq + 1)..];
                    }
                    else
                    {
                        var name = token[2..];
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        {
                            _options[name] = args[++i];
                        }
                        else
                        {
                            _options[name] = null;
                        }
                    }
                }
                else
                {
                    _positional.Add(token);
                }
            }
        }

        internal string? Command => _positional.FirstOrDefault();

        internal IReadOnlyList<string> Rest => _positional.Skip(1).ToList();

        /// <summary>Arguments after a literal "--", passed to a launched program verbatim.</summary>
        internal IReadOnlyList<string> Passthrough => _passthrough;

        internal bool Has(string name) => _options.ContainsKey(name);

        internal string? Opt(string name) => _options.TryGetValue(name, out var v) ? v : null;

        internal int Int(string name, int fallback)
        {
            var v = Opt(name);
            return v is not null && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
        }

        /// <summary>Reads an option that, when present, must carry a number (hex allowed).</summary>
        internal long? OptLong(string name)
        {
            var v = Opt(name);
            if (v is null)
            {
                return null;
            }

            return v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.Parse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : long.Parse(v, CultureInfo.InvariantCulture);
        }

        internal (int X, int Y) Point()
        {
            var rest = Rest;
            if (rest.Count >= 2 && int.TryParse(rest[0], out var x) && int.TryParse(rest[1], out var y))
            {
                return (x, y);
            }

            var fromOption = Pair("at") ?? throw new ArgumentException("a point is required, as 'X Y' or --at X,Y");
            return fromOption;
        }

        internal (int X, int Y)? Pair(string name)
        {
            var v = Opt(name);
            if (v is null)
            {
                return null;
            }

            var parts = v.Split(',');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var x) || !int.TryParse(parts[1], out var y))
            {
                throw new ArgumentException($"--{name} needs x,y");
            }

            return (x, y);
        }

        internal Rect? Crop()
        {
            var v = Opt("crop");
            if (v is null)
            {
                return null;
            }

            var parts = v.Split(',');
            if (parts.Length != 4 || parts.Any(p => !int.TryParse(p, out _)))
            {
                throw new ArgumentException("--crop needs x,y,w,h");
            }

            var n = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            if (n[2] <= 0 || n[3] <= 0)
            {
                throw new ArgumentException("--crop width and height must be positive");
            }

            return new Rect(n[0], n[1], n[2], n[3]);
        }
    }
}
