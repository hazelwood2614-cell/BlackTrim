using System.Globalization;

namespace ReaControlTarget;

/// <summary>
/// A tiny disposable target for desktop-automation testing. It exists only to be driven: one text
/// field, one button, one status label and a click counter, all with stable automation identifiers.
///
/// It never closes itself, so a test can rely on the window still being there between commands. The
/// caller closes it through the normal window-close path (WM_CLOSE), or kills the process it
/// launched if a run is abandoned.
/// </summary>
internal static class Program
{
    internal const string ExpectedText = "REA-UIA-1026";

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new TargetForm());
    }
}

internal sealed class TargetForm : Form
{
    private readonly TextBox _input;
    private readonly Button _verify;
    private readonly TextBox _status;
    private readonly TextBox _clicks;
    private int _clickCount;

    internal TargetForm()
    {
        Text = "REA Control Target";
        Name = "ReaControlTargetWindow";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 230);

        var inputLabel = new Label
        {
            Name = "InputLabel",
            Text = "Text to verify:",
            Location = new Point(16, 18),
            Size = new Size(110, 22)
        };

        _input = new TextBox
        {
            // WinForms exposes the control's Name as the UI Automation AutomationId.
            Name = "InputBox",
            AccessibleName = "InputBox",
            Location = new Point(132, 15),
            Size = new Size(360, 24)
        };

        _verify = new Button
        {
            Name = "VerifyButton",
            AccessibleName = "VerifyButton",
            Text = "Verify Input",
            Location = new Point(16, 58),
            Size = new Size(150, 32)
        };
        _verify.Click += OnVerifyClicked;

        // Status and counter are read-only text boxes rather than labels: WinForms labels expose
        // their accessible name (an identifier) but no readable value through UI Automation, while
        // a text box exposes ValuePattern, so a test can read the actual state instead of inferring it.
        _status = new TextBox
        {
            Name = "StatusBox",
            AccessibleName = "StatusBox",
            Text = "status: idle",
            Location = new Point(180, 62),
            Size = new Size(320, 24),
            ReadOnly = true,
            TabStop = false,
            BorderStyle = BorderStyle.FixedSingle
        };

        _clicks = new TextBox
        {
            Name = "ClickCountBox",
            AccessibleName = "ClickCountBox",
            Text = "Clicks: 0",
            Location = new Point(16, 108),
            Size = new Size(200, 24),
            ReadOnly = true,
            TabStop = false,
            BorderStyle = BorderStyle.FixedSingle
        };

        var hint = new Label
        {
            Name = "HintLabel",
            Text = "Expected text: " + Program.ExpectedText,
            Location = new Point(16, 150),
            Size = new Size(400, 22),
            ForeColor = SystemColors.GrayText
        };

        Controls.AddRange([inputLabel, _input, _verify, _status, _clicks, hint]);
    }

    private void OnVerifyClicked(object? sender, EventArgs e)
    {
        _clickCount++;
        _clicks.Text = string.Format(CultureInfo.InvariantCulture, "Clicks: {0}", _clickCount);
        _status.Text = _input.Text == Program.ExpectedText
            ? "status: OK matched"
            : string.Format(CultureInfo.InvariantCulture, "status: mismatch ('{0}')", _input.Text);
    }
}
