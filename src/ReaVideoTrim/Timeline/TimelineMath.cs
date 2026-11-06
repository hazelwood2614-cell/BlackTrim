using System.Globalization;

namespace ReaVideoTrim.Timeline;

/// <summary>
/// Conversions between timeline microseconds and screen pixels. Kept free of any UI type so the
/// arithmetic can be tested without a window: every rule about rounding and clamping lives here and
/// nowhere else.
/// </summary>
public static class TimelineMath
{
    /// <summary>The design's zoom range, in pixels per second of timeline.</summary>
    public const double MinPixelsPerSecond = 2.0;

    public const double MaxPixelsPerSecond = 600.0;

    /// <summary>Default snap distance. Snapping is defined in pixels, never in microseconds.</summary>
    public const int DefaultSnapTolerancePixels = 8;

    public const long MicrosecondsPerSecond = 1_000_000;

    public const double MinSpeedRatio = 0.25;

    public const double MaxSpeedRatio = 4.0;

    /// <summary>Returns the visible duration after remapping a source range at a validated speed.</summary>
    public static long TimelineDurationUs(long sourceDurationUs, double speedRatio)
    {
        if (sourceDurationUs <= 0 || !double.IsFinite(speedRatio) || speedRatio <= 0)
        {
            return 0;
        }

        return Math.Max(1, (long)Math.Round(sourceDurationUs / speedRatio, MidpointRounding.AwayFromZero));
    }

    /// <summary>Maps a timeline-relative offset into source media, retaining integer timeline storage.</summary>
    public static long TimelineOffsetToSourceUs(long timelineOffsetUs, double speedRatio, long sourceDurationUs)
    {
        if (timelineOffsetUs <= 0 || !double.IsFinite(speedRatio) || speedRatio <= 0)
        {
            return 0;
        }

        var mapped = (long)Math.Round(timelineOffsetUs * speedRatio, MidpointRounding.AwayFromZero);
        return Math.Clamp(mapped, 0, Math.Max(0, sourceDurationUs));
    }

    /// <summary>Returns the source length needed to fill a requested timeline length at this speed.</summary>
    public static long SourceDurationForTimelineUs(long timelineDurationUs, double speedRatio)
    {
        if (timelineDurationUs <= 0 || !double.IsFinite(speedRatio) || speedRatio <= 0)
        {
            return 0;
        }

        return Math.Max(1, (long)Math.Round(timelineDurationUs * speedRatio, MidpointRounding.AwayFromZero));
    }

    public static double ClampPixelsPerSecond(double pixelsPerSecond)
    {
        if (double.IsNaN(pixelsPerSecond) || double.IsInfinity(pixelsPerSecond))
        {
            return MinPixelsPerSecond;
        }

        return Math.Clamp(pixelsPerSecond, MinPixelsPerSecond, MaxPixelsPerSecond);
    }

    /// <summary>
    /// Timeline position to pixels, relative to <paramref name="scrollUs"/> (the time at the left
    /// edge). The result is a double so a caller can decide how to round for drawing; the model
    /// never stores it.
    /// </summary>
    public static double MicrosecondsToPixels(long microseconds, double pixelsPerSecond, long scrollUs = 0)
    {
        var pps = ClampPixelsPerSecond(pixelsPerSecond);
        return (microseconds - scrollUs) / (double)MicrosecondsPerSecond * pps;
    }

    /// <summary>
    /// Pixels to timeline microseconds. Rounding is half-away-from-zero and deterministic, so the
    /// same click on the same zoom always yields the same microsecond - no banker's rounding, no
    /// accumulated drift between a click and the value it stores.
    /// </summary>
    public static long PixelsToMicroseconds(double pixels, double pixelsPerSecond, long scrollUs = 0)
    {
        var pps = ClampPixelsPerSecond(pixelsPerSecond);
        var microseconds = pixels / pps * MicrosecondsPerSecond;
        return scrollUs + (long)Math.Round(microseconds, MidpointRounding.AwayFromZero);
    }

    /// <summary>How many microseconds one pixel covers at this zoom. Used for drag thresholds.</summary>
    public static long MicrosecondsPerPixel(double pixelsPerSecond)
    {
        var pps = ClampPixelsPerSecond(pixelsPerSecond);
        return Math.Max(1, (long)Math.Round(MicrosecondsPerSecond / pps, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Ruler step in microseconds, chosen from a 1-2-5 ladder so labels never crowd together. A
    /// step always spans at least <paramref name="minimumPixels"/> at the given zoom.
    /// </summary>
    public static long RulerStepUs(double pixelsPerSecond, double minimumPixels = 80)
    {
        var pps = ClampPixelsPerSecond(pixelsPerSecond);
        var minimumSeconds = minimumPixels / pps;

        var exponent = (int)Math.Floor(Math.Log10(Math.Max(minimumSeconds, 1e-6)));
        foreach (var multiplier in new[] { 1, 2, 5, 10 })
        {
            var seconds = multiplier * Math.Pow(10, exponent);
            if (seconds >= minimumSeconds)
            {
                return (long)Math.Round(seconds * MicrosecondsPerSecond, MidpointRounding.AwayFromZero);
            }
        }

        return 10 * (long)Math.Round(Math.Pow(10, exponent) * MicrosecondsPerSecond);
    }

    /// <summary>mm:ss.mmm below one hour, hh:mm:ss.mmm above it.</summary>
    public static string FormatTimecode(long microseconds)
    {
        var negative = microseconds < 0;
        var value = Math.Abs(microseconds);
        var totalMs = value / 1000;
        var ms = totalMs % 1000;
        var totalSeconds = totalMs / 1000;
        var seconds = totalSeconds % 60;
        var minutes = (totalSeconds / 60) % 60;
        var hours = totalSeconds / 3600;

        var text = hours > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:000}", hours, minutes, seconds, ms)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}.{2:000}", minutes, seconds, ms);

        return negative ? "-" + text : text;
    }

    /// <summary>Seconds for display and for the ffmpeg boundary only - never for editing maths.</summary>
    public static double ToSeconds(long microseconds) => microseconds / (double)MicrosecondsPerSecond;

    public static long FromSeconds(double seconds) =>
        (long)Math.Round(seconds * MicrosecondsPerSecond, MidpointRounding.AwayFromZero);

    /// <summary>Frame duration of a rational rate, rounded to the nearest microsecond.</summary>
    public static long FrameDurationUs(int fpsNum, int fpsDen)
    {
        if (fpsNum <= 0 || fpsDen <= 0)
        {
            return 0;
        }

        return (long)Math.Round(MicrosecondsPerSecond * (double)fpsDen / fpsNum, MidpointRounding.AwayFromZero);
    }

    /// <summary>Rounds a timeline position to the nearest output-frame boundary using rational fps.</summary>
    public static long SnapToFrameBoundary(long microseconds, int fpsNum, int fpsDen)
    {
        if (microseconds <= 0 || fpsNum <= 0 || fpsDen <= 0) return Math.Max(0, microseconds);
        var frame = (long)Math.Round(microseconds * (double)fpsNum / (MicrosecondsPerSecond * fpsDen),
            MidpointRounding.AwayFromZero);
        return (long)Math.Round(frame * (double)MicrosecondsPerSecond * fpsDen / fpsNum,
            MidpointRounding.AwayFromZero);
    }
}
