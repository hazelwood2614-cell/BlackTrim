using System.Globalization;

namespace ReaVideoTrim;

/// <summary>Everything the UI and the export path need to know about one imported source file.</summary>
public sealed class MediaInfo
{
    public string Path { get; init; } = string.Empty;
    public long FileSize { get; init; }
    public double Duration { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public string VideoCodec { get; init; } = string.Empty;
    public string PixelFormat { get; init; } = string.Empty;
    public long VideoFrameCount { get; init; }
    public string AudioCodec { get; init; } = string.Empty;
    public int AudioSampleRate { get; init; }
    public int AudioChannels { get; init; }

    public bool HasAudio => !string.IsNullOrEmpty(AudioCodec);

    /// <summary>Duration of one video frame, in seconds. Zero when the frame rate is unknown.</summary>
    public double FrameDuration => FrameRate > 0.001 ? 1.0 / FrameRate : 0.0;

    public double LastFrameStart => Duration > 0 ? Math.Max(0, Duration - FrameDuration) : 0;

    public string Summary =>
        string.Format(CultureInfo.InvariantCulture,
            "{0}  |  {1:0.000} s  |  {2}x{3}  |  {4:0.###} fps  |  video {5}  |  audio {6}",
            System.IO.Path.GetFileName(Path), Duration, Width, Height, FrameRate,
            VideoCodec, HasAudio ? $"{AudioCodec} {AudioSampleRate} Hz x{AudioChannels}" : "none");

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(new
    {
        path = Path,
        file_size = FileSize,
        duration_s = Duration,
        width = Width,
        height = Height,
        frame_rate = FrameRate,
        video_codec = VideoCodec,
        pixel_format = PixelFormat,
        video_frames = VideoFrameCount,
        audio_codec = AudioCodec,
        audio_sample_rate = AudioSampleRate,
        audio_channels = AudioChannels,
    }, JsonOpts.Instance);
}

/// <summary>A trim selection on the timeline, in seconds from the start of the source.</summary>
public readonly record struct TrimRange(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => EndSeconds - StartSeconds;

    public bool IsValid => EndSeconds > StartSeconds && StartSeconds >= 0;

    /// <summary>Clamps the range into [0, total] and keeps at least one frame of length.</summary>
    public TrimRange Clamp(double total, double minimumLength)
    {
        var start = Math.Clamp(StartSeconds, 0, Math.Max(0, total - minimumLength));
        var end = Math.Clamp(EndSeconds, start + minimumLength, total);
        return new TrimRange(start, end);
    }
}

/// <summary>Export options. Defaults mirror the reference application's documented defaults.</summary>
public sealed class ExportSettings
{
    /// <summary>Visual quality, libx264 CRF. Lower is better quality and a bigger file.</summary>
    public int Crf { get; set; } = 20;

    public string Preset { get; set; } = "medium";

    public int AudioBitrateKbps { get; set; } = 192;

    /// <summary>Frame rate written to the output. Null keeps the source frame rate.</summary>
    public double? FrameRate { get; set; }

    /// <summary>Width/height written to the output. Null keeps the source resolution.</summary>
    public int? Width { get; set; }

    public int? Height { get; set; }
}

public sealed class ExportResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public string SourcePath { get; init; } = string.Empty;
    public string OutputPath { get; init; } = string.Empty;
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    public double RequestedDuration { get; init; }
    public double ActualDuration { get; init; }
    public int ActualWidth { get; init; }
    public int ActualHeight { get; init; }
    public double ActualFrameRate { get; init; }
    public string VideoCodec { get; init; } = string.Empty;
    public string AudioCodec { get; init; } = string.Empty;
    public long OutputBytes { get; init; }
    public double ElapsedMs { get; init; }
    public string FfmpegArguments { get; init; } = string.Empty;
    public string Error { get; init; } = string.Empty;
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(new
    {
        success = Success,
        exit_code = ExitCode,
        source = SourcePath,
        output = OutputPath,
        start_s = StartSeconds,
        end_s = EndSeconds,
        requested_duration_s = RequestedDuration,
        actual_duration_s = ActualDuration,
        width = ActualWidth,
        height = ActualHeight,
        frame_rate = ActualFrameRate,
        video_codec = VideoCodec,
        audio_codec = AudioCodec,
        output_bytes = OutputBytes,
        elapsed_ms = ElapsedMs,
        ffmpeg_arguments = FfmpegArguments,
        error = Error,
        warnings = Warnings,
    }, JsonOpts.Instance);
}

internal static class JsonOpts
{
    public static readonly System.Text.Json.JsonSerializerOptions Instance = new()
    {
        WriteIndented = true,
    };
}
