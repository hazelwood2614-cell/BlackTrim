using System.Diagnostics;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Rendering;

public enum HardwareEncoder
{
    Software = 0,
    Nvenc,
    QuickSync,
    AmdAmf,
}

/// <summary>Hardware encoders available in the installed ffmpeg build, not a promise of driver readiness.</summary>
public sealed record HardwareProbeResult(IReadOnlySet<HardwareEncoder> Available, string Diagnostic)
{
    public bool Supports(HardwareEncoder encoder) => Available.Contains(encoder);

    public HardwareEncoder Preferred => Supports(HardwareEncoder.Nvenc) ? HardwareEncoder.Nvenc
        : Supports(HardwareEncoder.QuickSync) ? HardwareEncoder.QuickSync
        : Supports(HardwareEncoder.AmdAmf) ? HardwareEncoder.AmdAmf
        : HardwareEncoder.Software;
}

/// <summary>Parses ffmpeg's encoder inventory and falls back safely when probing is unavailable.</summary>
public static class HardwareProbe
{
    public static HardwareProbeResult Probe()
    {
        FfmpegLocator.Resolve();
        try
        {
            var psi = new ProcessStartInfo(FfmpegLocator.FfmpegPath, "-hide_banner -encoders")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return new HardwareProbeResult(new HashSet<HardwareEncoder>(), "ffmpeg could not start; using software encoding");
            }

            var output = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(10_000);
            return ParseEncoders(output + Environment.NewLine + stderr, process.ExitCode == 0
                ? "ffmpeg encoder inventory"
                : "ffmpeg encoder probe failed; using software encoding");
        }
        catch (Exception ex)
        {
            return new HardwareProbeResult(new HashSet<HardwareEncoder>(), "hardware probe unavailable: " + ex.GetType().Name);
        }
    }

    public static HardwareProbeResult ParseEncoders(string? output, string diagnostic = "encoder inventory")
    {
        var available = new HashSet<HardwareEncoder>();
        var text = output ?? string.Empty;
        if (text.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase)) available.Add(HardwareEncoder.Nvenc);
        if (text.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase)) available.Add(HardwareEncoder.QuickSync);
        if (text.Contains("h264_amf", StringComparison.OrdinalIgnoreCase)) available.Add(HardwareEncoder.AmdAmf);
        return new HardwareProbeResult(available, diagnostic);
    }

    public static string EncoderName(HardwareEncoder encoder) => encoder switch
    {
        HardwareEncoder.Nvenc => "h264_nvenc",
        HardwareEncoder.QuickSync => "h264_qsv",
        HardwareEncoder.AmdAmf => "h264_amf",
        _ => "libx264",
    };
}

/// <summary>A complete, portable output profile. Custom keeps the project's canvas and CRF settings.</summary>
public sealed record ExportProfile(
    string Id,
    string DisplayName,
    int Width,
    int Height,
    int FpsNum,
    int FpsDen,
    int VideoBitrateKbps,
    int MaxVideoBitrateKbps,
    int AudioBitrateKbps,
    string Description)
{
    public static readonly ExportProfile Custom = new("custom", "Custom / project canvas", 0, 0, 0, 1, 0, 0, 192,
        "Keep the project resolution and frame rate; use quality-based encoding.");
    public static readonly ExportProfile Hd60 = new("1080p60", "1080p 60 fps", 1920, 1080, 60, 1, 12_000, 18_000, 192,
        "High-motion 1080p delivery with a 18 Mbps ceiling.");
    public static readonly ExportProfile UltraHd30 = new("4k30", "4K 30 fps", 3840, 2160, 30, 1, 35_000, 53_000, 320,
        "4K delivery with a 53 Mbps ceiling.");
    public static readonly ExportProfile YouTube1080 = new("youtube-1080", "YouTube 1080p", 1920, 1080, 30, 1, 8_000, 12_000, 192,
        "YouTube-ready 1080p H.264/AAC delivery.");
    public static readonly ExportProfile SocialVertical = new("social-vertical", "Social vertical 1080×1920", 1080, 1920, 30, 1, 8_000, 12_000, 192,
        "Vertical social video delivery.");

    public static IReadOnlyList<ExportProfile> Standard { get; } = new[] { Custom, Hd60, UltraHd30, YouTube1080, SocialVertical };
}

public sealed record ExportOptions(ExportProfile Profile, HardwareEncoder Encoder, bool ValidateOutput = true);

/// <summary>
/// Production export façade: selects a profile and a known encoder, while preserving the renderer's
/// existing safe temporary-file, progress, and cancellation behaviour.
/// </summary>
public sealed class ExportEngine
{
    private readonly SequenceExporter _exporter = new();

    public event Action<double>? ProgressChanged
    {
        add => _exporter.ProgressChanged += value;
        remove => _exporter.ProgressChanged -= value;
    }

    public event Action<string>? LogLine
    {
        add => _exporter.LogLine += value;
        remove => _exporter.LogLine -= value;
    }

    public static ExportOptions ResolveOptions(ExportProfile profile, HardwareProbeResult probe, bool useHardware) =>
        new(profile, useHardware ? probe.Preferred : HardwareEncoder.Software);

    public Task<SequenceExportResult> ExportAsync(ProjectFile project, string outputPath, ExportOptions options,
        string? logPath, CancellationToken cancellation)
    {
        var profiledProject = ApplyProfile(project, options.Profile);
        var request = CreateRequest(options);
        return _exporter.ExportAsync(profiledProject, outputPath, request, logPath, cancellation);
    }

    public static ExportRequest CreateRequest(ExportOptions options) => new()
    {
        Preset = options.Encoder == HardwareEncoder.Software ? "medium" : "p5",
        VideoEncoder = HardwareProbe.EncoderName(options.Encoder),
        VideoBitrateKbps = options.Profile.VideoBitrateKbps,
        MaxVideoBitrateKbps = options.Profile.MaxVideoBitrateKbps,
        AudioBitrateKbps = options.Profile.AudioBitrateKbps,
        ValidateOutput = options.ValidateOutput,
    };

    public static ProjectFile ApplyProfile(ProjectFile project, ExportProfile profile)
    {
        if (profile.Width <= 0 || profile.Height <= 0 || profile.FpsNum <= 0 || profile.FpsDen <= 0)
        {
            return project;
        }

        var copy = project.Clone();
        return new ProjectFile
        {
            SchemaVersion = copy.SchemaVersion,
            Id = copy.Id,
            Name = copy.Name,
            CreatedUtcUs = copy.CreatedUtcUs,
            ModifiedUtcUs = copy.ModifiedUtcUs,
            Canvas = copy.Canvas with { Width = profile.Width, Height = profile.Height, FpsNum = profile.FpsNum, FpsDen = profile.FpsDen },
            Assets = copy.Assets,
            Tracks = copy.Tracks,
        };
    }
}
