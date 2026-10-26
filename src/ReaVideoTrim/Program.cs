using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ReaVideoTrim;

internal static class Program
{
    /// <summary>
    /// A WinExe has no console of its own. For the non-interactive modes we attach to the console
    /// that launched us so output is visible in the calling terminal as well as in the report file.
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [STAThread]
    private static int Main(string[] args)
    {
        // The project preview is a GUI mode that also takes a switch, so it is matched before the
        // console-mode branch; otherwise every "--" argument is treated as a command-line verb.
        var previewProject = args.Length >= 2 && args[0].Equals("--preview-project", StringComparison.Ordinal);

        if (!previewProject && args.Length > 0 && args[0].StartsWith("--", StringComparison.Ordinal))
        {
            AttachConsole(-1);
            try
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(stdout);
                Console.SetError(stderr);
            }
            catch
            {
                // Without a parent console the report files are still written.
            }

            return CommandLine.Run(args);
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // Opens straight into the project preview, so a project can be launched from a shell or a
        // shortcut without going through the single-clip window first.
        if (previewProject)
        {
            var load = ReaVideoTrim.Timeline.ProjectStore.Load(args[1]);
            if (!load.Ok || load.Project is null)
            {
                MessageBox.Show(load.Message ?? "The project could not be opened.",
                    "REA Video Trim", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }

            Application.Run(new ProjectPreviewForm(load.Project, load.Path));
            return 0;
        }

        try
        {
            Application.Run(new MainForm());
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "The application failed to start.\n\n" + ex,
                "REA Video Trim",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }
}
