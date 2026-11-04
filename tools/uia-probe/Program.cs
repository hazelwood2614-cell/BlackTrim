using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace UiaProbe;

/// <summary>
/// Minimal probe over Microsoft UI Automation (the first-party framework that FlaUI, pywinauto and
/// the various desktop-control MCP servers all wrap).
///
/// It performs no input injection of its own: every action is a UI Automation call — SetFocus,
/// ValuePattern.SetValue, InvokePattern.Invoke, WindowPattern.Close — and every result is read back
/// through UI Automation, so "the API returned" is never mistaken for "the application changed".
///
/// Generic commands (controls / value / set / invoke / close) work on any window whose controls
/// expose a UI Automation provider. The run-dialog commands are kept from the earlier investigation.
/// </summary>
internal static class Program
{
    private static readonly List<(string Key, object? Value)> Facts = [];
    private static bool _json;

    /// <summary>
    /// A window reached by handle instead of by name.
    ///
    /// UI Automation's root children do not include every owned dialog: a Win32 common file dialog
    /// opened from a WinForms window was invisible to a name search even though WindowFromPoint found
    /// its #32770 window. `--hwnd` attaches straight to that handle with AutomationElement.FromHandle,
    /// which is how a dialog is driven when its presence in the tree cannot be relied on.
    /// </summary>
    private static AutomationElement? _byHandle;

    private static int Main(string[] rawArgs)
    {
        InitializeDpiAwareness();
        _json = rawArgs.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
        var args = rawArgs.Where(a => !a.StartsWith("--json", StringComparison.OrdinalIgnoreCase)).ToArray();
        var command = args.Length > 0 ? args[0] : "help";

        var hwndText = Option(args, "hwnd");
        if (hwndText is not null)
        {
            var raw = hwndText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.Parse(hwndText[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : long.Parse(hwndText, CultureInfo.InvariantCulture);
            _byHandle = AutomationElement.FromHandle(new IntPtr(raw));
        }

        int code;
        try
        {
            code = command.ToLowerInvariant() switch
            {
                "windows" => CmdWindows(),
                "dump" => CmdDump(Target(Option(args, "title"))),
                "controls" => CmdControls(Target(Option(args, "title"))),
                "poll" => CmdPoll(Target(Option(args, "title")), Option(args, "id"), Option(args, "name-prefix"),
                    OptionInt(args, "timeout", 8000), OptionInt(args, "interval", 40), Option(args, "ready-file")),
                "value" => CmdValue(Target(Option(args, "title")), Option(args, "id")),
                "set" => CmdSet(Target(Option(args, "title")), Option(args, "id"), Option(args, "text")),
                "invoke" => CmdInvoke(Target(Option(args, "title")), Option(args, "id")),
                "close" => CmdClose(Target(Option(args, "title")), OptionInt(args, "timeout", 10000)),
                "open-run" => CmdOpenRun(),
                "run-state" => CmdRunState(),
                "focus-edit" => CmdFocusEdit(),
                "set-edit" => CmdSetEdit(Option(args, "text") ?? "uia-probe-test-string"),
                "click-cancel" => CmdClickCancel(),
                "help" or "--help" or "-h" => CmdHelp(),
                _ => Fail($"unknown command '{command}'")
            };
        }
        catch (Exception ex)
        {
            Fact("error", ex.GetType().Name + ": " + ex.Message);
            code = 2;
        }

        Fact("ok", code == 0);
        Emit();
        return code;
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

    private static int Fail(string message)
    {
        Fact("error", message);
        return 1;
    }

    private static void Emit()
    {
        if (!_json)
        {
            Console.Out.Flush();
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
        Console.Out.Flush();
    }

    private static string JsonValue(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        int or long or double or float => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        string s => Quote(s),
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

    private static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--" + name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static int OptionInt(string[] args, string name, int fallback) =>
        int.TryParse(Option(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static int CmdHelp()
    {
        Console.WriteLine("""
            uiaprobe - Microsoft UI Automation probe (reads and acts through UIA only)

              windows                      top-level UIA windows
            every window command also takes --hwnd 0xNNN to attach to a handle directly
            (needed for owned dialogs that UI Automation does not list as root children)
              dump --title S               bounded UIA tree of a window
              controls --title S           every UIA control in a window, with automation ids and centres
              value --title S --id ID      read a control's value/text
              poll --title S --id ID | --name-prefix S [--timeout ms] [--interval ms] [--ready-file P]
                                           (the ready file is written once the watch is armed, so a caller
                                           can act on a control only after the instrument is watching)
                                           watch one control and report when its value changed, and how
                                           long after the poll started. This is the responsiveness
                                           instrument: one process watches the control every few
                                           milliseconds, so the reading is not the cost of starting a
                                           probe. Timestamps are UTC, so a caller can line the change up
                                           with the moment it sent a command.
              set --title S --id ID --text S
                                           set a control's value, then read it back
              invoke --title S --id ID     invoke a control (UI Automation click), then report
              close --title S [--timeout ms]
                                           close a window normally (WM_CLOSE) and verify it is gone

            run-dialog (earlier investigation): open-run | run-state | focus-edit | set-edit | click-cancel

            Exit code 0 = the command's own verification passed. --json for machine-readable output.
            """);
        return 0;
    }

    // ------------------------------------------------------------------ DPI

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    private static void InitializeDpiAwareness()
    {
        try
        {
            // Keep UI Automation rectangles in the same physical-pixel space as the capture and
            // input tools.
            _ = SetProcessDpiAwarenessContext(new IntPtr(-4));
        }
        catch
        {
            // Older build; rectangles stay virtualised but self-consistent.
        }
    }

    // ------------------------------------------------------------------ helpers

    private static AutomationElement? FindWindowByName(string name, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var condition = new PropertyCondition(AutomationElement.NameProperty, name);
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                var element = AutomationElement.RootElement.FindFirst(TreeScope.Children, condition);
                if (element is not null)
                {
                    return element;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Window vanished between search and read; retry.
            }

            Thread.Sleep(200);
        }

        return null;
    }

    private static AutomationElement? FindWindowByContains(string title)
    {
        try
        {
            foreach (AutomationElement element in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
            {
                try
                {
                    if (element.Current.Name.Contains(title, StringComparison.OrdinalIgnoreCase))
                    {
                        return element;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // Ignore.
                }
            }
        }
        catch (ElementNotAvailableException)
        {
            // Ignore.
        }

        return null;
    }

    /// <summary>Placeholder title used when the window was selected by handle.</summary>
    private static string? Target(string? title) => _byHandle is null ? title : title ?? "(hwnd)";

    private static AutomationElement? Window(string title, int timeoutMs = 5000) =>
        _byHandle ?? FindWindowByName(title, timeoutMs) ?? FindWindowByContains(title);

    private static AutomationElement? FindControl(AutomationElement window, string id)
    {
        var byId = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        return byId ?? window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, id));
    }

    private static string ControlTypeName(AutomationElement element) =>
        element.Current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty);

    private static string ReadText(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var raw) && raw is ValuePattern value)
        {
            return value.Current.Value;
        }

        return element.Current.Name;
    }

    /// <summary>
    /// The cached property set that 'controls' needs.
    ///
    /// Every <c>Current.*</c> read is its own cross-process call, and 'controls' reads eleven of them
    /// per element. On the workspace (a hundred controls) the live version took ~850 ms per call,
    /// which is what made the acceptance test's responsiveness poll look like an 18-second stall in
    /// the application. Fetching the properties with the enumeration removes that probe cost.
    /// </summary>
    private static CacheRequest BuildControlCache()
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsKeyboardFocusableProperty);
        cache.Add(AutomationElement.HasKeyboardFocusProperty);
        cache.Add(ValuePattern.Pattern);
        cache.Add(ValuePattern.ValueProperty);
        return cache;
    }

    /// <summary>The value of a cached element: its ValuePattern text, else its name.</summary>
    private static string CachedText(AutomationElement element)
    {
        try
        {
            if (element.TryGetCachedPattern(ValuePattern.Pattern, out var raw) && raw is ValuePattern value)
            {
                return value.Current.Value;
            }
        }
        catch (ElementNotAvailableException)
        {
            // Fall through to the name.
        }
        catch (InvalidOperationException)
        {
            // The pattern is not cached for this element.
        }

        return element.Cached.Name;
    }

    private static string CachedControlTypeName(AutomationElement element) =>
        element.Cached.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty);

    private static string RectText(AutomationElement element)
    {
        var r = element.Current.BoundingRectangle;
        return $"{(int)r.Left},{(int)r.Top} {(int)r.Width}x{(int)r.Height}";
    }

    private static string CentreText(AutomationElement element)
    {
        var r = element.Current.BoundingRectangle;
        return $"{(int)(r.Left + r.Width / 2)},{(int)(r.Top + r.Height / 2)}";
    }

    private static string Describe(AutomationElement element)
    {
        try
        {
            return $"name='{element.Current.Name}' class='{element.Current.ClassName}' automationId='{element.Current.AutomationId}' " +
                   $"type={ControlTypeName(element)} hwnd=0x{element.Current.NativeWindowHandle:X} pid={element.Current.ProcessId} " +
                   $"rect={RectText(element)} center={CentreText(element)}";
        }
        catch (ElementNotAvailableException)
        {
            return "(element no longer available)";
        }
    }

    // ------------------------------------------------------------------ generic commands

    private static int CmdWindows()
    {
        var count = 0;
        foreach (AutomationElement element in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
        {
            try
            {
                if (element.Current.Name.Length == 0)
                {
                    continue;
                }

                Fact($"window[{count++}]", Describe(element));
            }
            catch (ElementNotAvailableException)
            {
                // Vanished mid-enumeration.
            }
        }

        Fact("count", count);
        return 0;
    }

    private static int CmdDump(string? title)
    {
        if (title is null)
        {
            return Fail("dump needs --title");
        }

        var window = Window(title);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        Fact("window", Describe(window));
        var stack = new Stack<(AutomationElement Element, int Depth)>();
        stack.Push((window, 0));
        var shown = 0;

        while (stack.Count > 0 && shown < 60)
        {
            var (element, depth) = stack.Pop();
            if (depth > 0)
            {
                Fact($"node[{shown}]", new string(' ', depth * 2) + Describe(element));
            }

            shown++;
            if (depth >= 4)
            {
                continue;
            }

            AutomationElementCollection children;
            try
            {
                children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
            }
            catch (ElementNotAvailableException)
            {
                continue;
            }

            foreach (AutomationElement child in children)
            {
                stack.Push((child, depth + 1));
            }
        }

        Fact("node_count", shown);
        return 0;
    }

    private static int CmdControls(string? title)
    {
        if (title is null)
        {
            return Fail("controls needs --title");
        }

        var window = Window(title);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        Fact("window", Describe(window));
        var rows = new List<Dictionary<string, object?>>();
        var all = new List<AutomationElement>();
        try
        {
            var cache = BuildControlCache();
            using (cache.Activate())
            {
                foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                {
                    all.Add(element);
                }
            }
        }
        catch (ElementNotAvailableException)
        {
            return Fail("the window disappeared while its controls were being read");
        }

        var index = 0;
        foreach (var element in all)
        {
            try
            {
                var cached = element.Cached;
                var rect = cached.BoundingRectangle;
                var row = new Dictionary<string, object?>
                {
                    ["index"] = index,
                    ["type"] = CachedControlTypeName(element),
                    ["name"] = cached.Name,
                    ["automation_id"] = cached.AutomationId,
                    ["class"] = cached.ClassName,
                    ["rect"] = $"{(int)rect.Left},{(int)rect.Top} {(int)rect.Width}x{(int)rect.Height}",
                    ["center"] = $"{(int)(rect.Left + rect.Width / 2)},{(int)(rect.Top + rect.Height / 2)}",
                    ["enabled"] = cached.IsEnabled,
                    ["focusable"] = cached.IsKeyboardFocusable,
                    ["focused"] = cached.HasKeyboardFocus,
                    ["value"] = CachedText(element)
                };

                rows.Add(row);
                Fact($"control[{index++}]", $"{row["type"],-12} id='{row["automation_id"]}' name='{row["name"]}' value='{row["value"]}' " +
                                           $"center={row["center"]} enabled={row["enabled"]} focusable={row["focusable"]} focused={row["focused"]}");
            }
            catch (ElementNotAvailableException)
            {
                // Skip controls that vanished.
            }
        }

        Fact("control_count", rows.Count);
        Fact("controls", rows);
        return rows.Count > 0 ? 0 : 1;
    }

    private static int CmdValue(string? title, string? id)
    {
        if (title is null || id is null)
        {
            return Fail("value needs --title and --id");
        }

        var window = Window(title);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        var control = FindControl(window, id);
        if (control is null)
        {
            return Fail($"control '{id}' was not found in '{title}'");
        }

        var text = ReadText(control);
        Fact("control", Describe(control));
        Fact("value", text);
        return 0;
    }

    private static int CmdSet(string? title, string? id, string? text)
    {
        if (title is null || id is null || text is null)
        {
            return Fail("set needs --title, --id and --text");
        }

        var window = Window(title);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        var control = FindControl(window, id);
        if (control is null)
        {
            return Fail($"control '{id}' was not found in '{title}'");
        }

        if (!control.TryGetCurrentPattern(ValuePattern.Pattern, out var raw) || raw is not ValuePattern value)
        {
            return Fail($"control '{id}' does not expose ValuePattern");
        }

        Fact("control", Describe(control));
        Fact("value_before", value.Current.Value);
        value.SetValue(text);
        Thread.Sleep(150);
        var readBack = value.Current.Value;
        Fact("requested", text);
        Fact("value_after", readBack);
        Fact("round_trip_matches", readBack == text);
        return readBack == text ? 0 : 1;
    }

    private static int CmdInvoke(string? title, string? id)
    {
        if (title is null || id is null)
        {
            return Fail("invoke needs --title and --id");
        }

        var window = Window(title);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        var control = FindControl(window, id);
        if (control is null)
        {
            return Fail($"control '{id}' was not found in '{title}'");
        }

        if (!control.TryGetCurrentPattern(InvokePattern.Pattern, out var raw) || raw is not InvokePattern invoke)
        {
            return Fail($"control '{id}' does not expose InvokePattern");
        }

        Fact("control", Describe(control));
        invoke.Invoke();
        Fact("invoked", true);
        return 0;
    }

    /// <summary>
    /// Watches one control and reports the moment its value changed.
    ///
    /// Measuring how long an application takes to answer a command needs an instrument whose own cost
    /// is far below the answer time and whose cost does not grow with the command. Asking 'controls'
    /// again and again does neither: it walks the whole tree, so every sample costs hundreds of
    /// milliseconds and a polling loop turned an ordinary repaint into an apparent 18-second stall.
    /// One process watching a single control every few milliseconds does neither.
    /// </summary>
    private static int CmdPoll(string? title, string? id, string? namePrefix, int timeoutMs, int intervalMs, string? readyFile)
    {
        if (title is null || (id is null && namePrefix is null))
        {
            return Fail("poll needs --title and one of --id or --name-prefix");
        }

        var window = Window(title);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        var control = id is not null
            ? FindControl(window, id)
            : window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, namePrefix));

        if (control is null && namePrefix is not null)
        {
            foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                if (element.Current.Name.StartsWith(namePrefix, StringComparison.Ordinal))
                {
                    control = element;
                    break;
                }
            }
        }

        if (control is null)
        {
            return Fail("the control to watch was not found");
        }

        // Arming the watch takes a tree walk, so a caller that wants to line a command up with the
        // change cannot just sleep and hope: it waits for this file instead.
        if (readyFile is not null)
        {
            File.WriteAllText(readyFile, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        }

        var startedUtc = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();
        var first = ReadText(control);
        var samples = 1;
        var changedAfterMs = -1.0;
        var changedUtc = startedUtc;
        var last = first;

        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(Math.Max(1, intervalMs));
            try
            {
                last = ReadText(control);
            }
            catch (ElementNotAvailableException)
            {
                break;
            }

            samples++;
            if (!string.Equals(last, first, StringComparison.Ordinal))
            {
                changedAfterMs = watch.Elapsed.TotalMilliseconds;
                changedUtc = DateTime.UtcNow;
                break;
            }
        }

        watch.Stop();
        Fact("control", Describe(control));
        Fact("watch", namePrefix ?? id ?? string.Empty);
        Fact("started_utc", startedUtc.ToString("o", CultureInfo.InvariantCulture));
        Fact("changed_utc", changedUtc.ToString("o", CultureInfo.InvariantCulture));
        Fact("first_value", first);
        Fact("last_value", last);
        Fact("changed", changedAfterMs >= 0);
        Fact("changed_after_ms", Math.Round(changedAfterMs, 1));
        Fact("samples", samples);
        Fact("interval_ms", intervalMs);
        return changedAfterMs >= 0 ? 0 : 1;
    }

    private static int CmdClose(string? title, int timeoutMs)
    {
        if (title is null)
        {
            return Fail("close needs --title");
        }

        var window = Window(title, 2000);
        if (window is null)
        {
            return Fail($"no top-level UIA window named like '{title}'");
        }

        Fact("window", Describe(window));
        if (window.TryGetCurrentPattern(WindowPattern.Pattern, out var raw) && raw is WindowPattern pattern)
        {
            try
            {
                pattern.Close();
                Fact("close_method", "WindowPattern.Close (WM_CLOSE)");
            }
            catch (Exception ex)
            {
                return Fail($"WindowPattern.Close failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        else
        {
            return Fail("the window does not expose WindowPattern");
        }

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (FindWindowByName(title, 100) is null)
            {
                Fact("closed", true);
                return 0;
            }

            Thread.Sleep(200);
        }

        Fact("closed", false);
        return 1;
    }

    // ------------------------------------------------------------------ Run-dialog commands (earlier investigation)

    private static AutomationElement? RunWindow() => FindWindowByName("Run", 2000);

    private static AutomationElement? RunEdit(AutomationElement window) =>
        window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));

    private static AutomationElement? RunCancel(AutomationElement window) =>
        window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Cancel")));

    private static int CmdOpenRun()
    {
        var psi = new ProcessStartInfo("explorer.exe", "shell:::{2559a1f3-21d7-11d4-bda0-00c04f79efbc}") { UseShellExecute = true };
        using var process = Process.Start(psi);
        Fact("launcher_pid", process?.Id ?? 0);
        var window = FindWindowByName("Run", 15000);
        if (window is null)
        {
            return Fail("the Run dialog did not appear within 15 s");
        }

        Fact("window", Describe(window));
        return 0;
    }

    private static int CmdRunState()
    {
        var window = RunWindow();
        if (window is null)
        {
            return Fail("the Run dialog is not open");
        }

        Fact("window", Describe(window));
        var edit = RunEdit(window);
        if (edit is null)
        {
            return Fail("no Edit control was found in the Run dialog through UI Automation");
        }

        Fact("edit", Describe(edit));
        Fact("edit_enabled", edit.Current.IsEnabled);
        Fact("edit_keyboard_focusable", edit.Current.IsKeyboardFocusable);
        Fact("edit_has_keyboard_focus", edit.Current.HasKeyboardFocus);
        Fact("edit_value", ReadText(edit));

        var cancel = RunCancel(window);
        Fact("cancel", cancel is null ? "(not found)" : Describe(cancel));
        if (cancel is not null)
        {
            Fact("cancel_center", CentreText(cancel));
        }

        return 0;
    }

    private static int CmdFocusEdit()
    {
        var window = RunWindow();
        if (window is null)
        {
            return Fail("the Run dialog is not open");
        }

        var edit = RunEdit(window);
        if (edit is null)
        {
            return Fail("no Edit control found");
        }

        Fact("focus_before", edit.Current.HasKeyboardFocus);
        edit.SetFocus();
        for (var i = 0; i < 20; i++)
        {
            if (edit.Current.HasKeyboardFocus)
            {
                Fact("focus_after", true);
                Fact("verified_after_ms", (i + 1) * 50);
                return 0;
            }

            Thread.Sleep(50);
        }

        Fact("focus_after", edit.Current.HasKeyboardFocus);
        return Fail("SetFocus returned but UI Automation still reports the field as not focused");
    }

    private static int CmdSetEdit(string text)
    {
        var window = RunWindow();
        if (window is null)
        {
            return Fail("the Run dialog is not open");
        }

        var edit = RunEdit(window);
        if (edit is null)
        {
            return Fail("no Edit control found");
        }

        if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out var raw) || raw is not ValuePattern value)
        {
            return Fail("the field does not expose ValuePattern");
        }

        value.SetValue(text);
        Thread.Sleep(150);
        var readBack = value.Current.Value;
        Fact("requested", text);
        Fact("value_after", readBack);
        Fact("round_trip_matches", readBack == text);
        return readBack == text ? 0 : 1;
    }

    private static int CmdClickCancel()
    {
        var window = RunWindow();
        if (window is null)
        {
            return Fail("the Run dialog is not open");
        }

        var cancel = RunCancel(window);
        if (cancel is null)
        {
            return Fail("no Cancel button found");
        }

        Fact("cancel_center", CentreText(cancel));
        if (!cancel.TryGetCurrentPattern(InvokePattern.Pattern, out var raw) || raw is not InvokePattern invoke)
        {
            return Fail("the Cancel button does not expose InvokePattern");
        }

        invoke.Invoke();
        var deadline = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < deadline)
        {
            if (RunWindow() is null)
            {
                Fact("dialog_closed", true);
                return 0;
            }

            Thread.Sleep(200);
        }

        Fact("dialog_closed", false);
        return Fail("Cancel was invoked but the Run dialog is still present");
    }
}
