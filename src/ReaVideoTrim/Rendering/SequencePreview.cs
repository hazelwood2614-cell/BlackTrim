using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Rendering;

/// <summary>
/// The temporary preview pipeline: the sequence is rendered once into a low-resolution proxy, and
/// that proxy is then seeked and played frame by frame with the same decoder the single-clip window
/// already uses.
///
/// Why a proxy instead of live compositing: a real-time compositor is Milestone C's job (it needs to
/// run inside an editing UI with a scrub loop). What Milestone B must prove is that the timeline can
/// be *seen* exactly as it will be exported, and rendering the export graph once at preview size does
/// that without a second rendering implementation that could disagree with the exporter. The trade is
/// a preparation delay before playback, which the window reports rather than hides.
/// </summary>
public sealed class SequencePreview : IDisposable
{
    // Preview processes can coexist (for example, a verification run and an editor session). Keep
    // freshly rendered proxies process-local so one process never replaces a file still decoded by
    // another. Existing completed shared cache entries are still reused below.
    private static readonly Dictionary<string, string> ProcessProxyCache = new();
    private static readonly object ProcessProxyCacheGate = new();
    private SequencePreview(ProjectFile project, string proxyPath, MediaInfo proxyInfo)
    {
        Project = project;
        ProxyPath = proxyPath;
        ProxyInfo = proxyInfo;
    }

    public ProjectFile Project { get; }

    public string ProxyPath { get; }

    public MediaInfo ProxyInfo { get; }

    public double Duration => ProxyInfo.Duration;

    public long TotalFrames => SequenceEvaluator.TotalFrames(Project);

    public double Fps => Project.Canvas.Fps;

    private FrameSource? _player;

    /// <summary>Renders (or reuses) the proxy at a reduced canvas size and inspects it.</summary>
    public static SequencePreview Prepare(ProjectFile project, int maxWidth = 960, bool force = false)
    {
        var proxy = RenderProxy(project, maxWidth, out var path, force);
        if (!proxy.Success)
        {
            throw new InvalidOperationException("the preview could not be prepared: " + proxy.Error);
        }

        var info = MediaProbe.Inspect(path);
        return new SequencePreview(project, path, info);
    }

    /// <summary>Renders the preview-sized proxy to a chosen path; used by the CLI and by tests.</summary>
    public static SequenceExportResult PrepareTo(ProjectFile project, int maxWidth, string outputPath)
    {
        var canvas = PreviewCanvas(project, maxWidth);
        var proxyProject = RenderPlanBuilder.WithCanvas(project, canvas.Width, canvas.Height, null, null);
        var request = new ExportRequest { Crf = 30, Preset = "veryfast", AudioBitrateKbps = 128 };
        var exporter = new SequenceExporter();
        return exporter.Export(proxyProject, outputPath, request, null, CancellationToken.None);
    }

    public static (int Width, int Height) PreviewCanvas(ProjectFile project, int maxWidth)
    {
        var width = Math.Min(project.Canvas.Width, Math.Max(64, maxWidth));
        var scale = width / (double)project.Canvas.Width;
        var height = (int)Math.Round(project.Canvas.Height * scale);
        width -= width % 2;
        height -= height % 2;
        return (Math.Max(2, width), Math.Max(2, height));
    }

    private static SequenceExportResult RenderProxy(ProjectFile project, int maxWidth, out string path, bool force)
    {
        var canvas = PreviewCanvas(project, maxWidth);
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "REA Video Trim", "preview");
        Directory.CreateDirectory(directory);

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            project.Id + "|" + canvas.Width + "x" + canvas.Height + "|" + ProjectStore.Serialize(project))))[..16];
        var sharedPath = Path.Combine(directory, $"proxy-{key}.mp4");

        if (!force && File.Exists(sharedPath))
        {
            path = sharedPath;
            return new SequenceExportResult { Success = true, OutputPath = path };
        }

        lock (ProcessProxyCacheGate)
        {
            if (!force && ProcessProxyCache.TryGetValue(key, out var cachedPath) && File.Exists(cachedPath))
            {
                path = cachedPath;
                return new SequenceExportResult { Success = true, OutputPath = path };
            }
        }

        path = Path.Combine(directory, $"proxy-{key}-{Environment.ProcessId}.mp4");

        var proxyProject = RenderPlanBuilder.WithCanvas(project, canvas.Width, canvas.Height, null, null);
        var request = new ExportRequest
        {
            Crf = 30,
            Preset = "veryfast",
            AudioBitrateKbps = 128,
            KeepValidatedTemporaryOutput = true,
        };
        var result = new SequenceExporter().Export(proxyProject, path, request, null, CancellationToken.None);
        if (result.Success)
        {
            path = result.OutputPath;
            lock (ProcessProxyCacheGate)
            {
                ProcessProxyCache[key] = path;
            }
        }

        return result;
    }

    /// <summary>One composited frame of the timeline, decoded from the proxy.</summary>
    public Bitmap? GrabFrame(double seconds)
    {
        var clamped = Math.Clamp(seconds, 0, Math.Max(0, ProxyInfo.Duration - 0.001));
        return FrameSource.GrabFrame(ProxyInfo, clamped);
    }

    public void Play(double fromSeconds)
    {
        Stop();
        _player = FrameSource.Start(ProxyInfo, Math.Clamp(fromSeconds, 0, ProxyInfo.Duration));
    }

    public Bitmap? NextFrame() => _player?.TryReadFrame();

    public void Stop()
    {
        _player?.Dispose();
        _player = null;
    }

    public void Dispose() => Stop();
}
