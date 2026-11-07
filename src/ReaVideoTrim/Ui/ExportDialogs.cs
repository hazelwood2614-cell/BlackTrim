using System.Drawing;
using System.Windows.Forms;
using ReaVideoTrim.Rendering;

namespace ReaVideoTrim.Ui;

internal sealed class ExportOptionsDialog : Form
{
    private readonly ComboBox _profiles = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly CheckBox _hardware = new() { AutoSize = true, Text = "Use detected hardware encoder when available" };
    private readonly Label _detail = new() { AutoSize = false, Height = 46, ForeColor = UiTheme.TextDim };
    private readonly HardwareProbeResult _probe;

    public ExportOptionsDialog(HardwareProbeResult probe)
    {
        _probe = probe;
        Text = "Export settings";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(430, 220);
        BackColor = UiTheme.Panel;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body(9f);

        _profiles.DataSource = ExportProfile.Standard.ToList();
        _profiles.DisplayMember = nameof(ExportProfile.DisplayName);
        _profiles.SelectedItem = ExportProfile.Custom;
        _profiles.SelectedIndexChanged += (_, _) => RefreshDetail();

        _hardware.Enabled = probe.Preferred != HardwareEncoder.Software;
        _hardware.Checked = _hardware.Enabled;
        _hardware.Text = _hardware.Enabled
            ? "Use " + HardwareProbe.EncoderName(probe.Preferred) + " when available"
            : "Hardware encoder not available — use libx264";

        var ok = new Button { Text = "Continue…", DialogResult = DialogResult.OK, Width = 100, Height = 29 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 82, Height = 29 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 14, 16, 8) };
        body.Controls.Add(_detail);
        body.Controls.Add(_hardware);
        body.Controls.Add(new Label { Text = "Profile", AutoSize = true, Dock = DockStyle.Top, ForeColor = UiTheme.Text });
        body.Controls.Add(_profiles);
        Controls.Add(body);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;
        RefreshDetail();
    }

    public ExportOptions Options => ExportEngine.ResolveOptions(
        (ExportProfile)_profiles.SelectedItem!, _probe, _hardware.Checked);

    private void RefreshDetail()
    {
        if (_profiles.SelectedItem is ExportProfile profile)
        {
            _detail.Text = profile.Description + Environment.NewLine + _probe.Diagnostic;
        }
    }
}

internal sealed class ExportProgressDialog : Form
{
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Height = 20, Minimum = 0, Maximum = 100 };
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 34, TextAlign = ContentAlignment.MiddleLeft, ForeColor = UiTheme.Text };
    private readonly Button _cancel = new() { Text = "Cancel export", Dock = DockStyle.Bottom, Height = 30 };
    private bool _completed;

    public ExportProgressDialog()
    {
        Text = "Exporting";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(370, 112);
        BackColor = UiTheme.Panel;
        Font = UiTheme.Body(9f);
        Padding = new Padding(14, 12, 14, 12);
        _status.Text = "Preparing export…";
        _cancel.Click += (_, _) => CancelRequested?.Invoke();
        FormClosing += (_, e) =>
        {
            if (!_completed)
            {
                e.Cancel = true;
                CancelRequested?.Invoke();
            }
        };
        Controls.Add(_progress);
        Controls.Add(_status);
        Controls.Add(_cancel);
    }

    public event Action? CancelRequested;

    public void Report(double fraction, string detail)
    {
        _progress.Value = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
        _status.Text = detail;
    }

    public void Complete(string detail)
    {
        _completed = true;
        _status.Text = detail;
        _cancel.Text = "Close";
        _cancel.Click += (_, _) => Close();
    }
}
