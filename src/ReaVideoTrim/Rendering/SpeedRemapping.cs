using System.Globalization;

namespace ReaVideoTrim.Rendering;

/// <summary>FFmpeg fragments for clip speed changes. Audio uses only atempo, preserving pitch.</summary>
public static class SpeedRemapping
{
    public static string VideoSetPts(double speedRatio) =>
        $"setpts=PTS/{speedRatio.ToString("0.########", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// FFmpeg's atempo supports 0.5 through 2.0 per stage. Split larger adjustments into valid
    /// stages so the editor's complete 0.25x–4x model range remains pitch-correct.
    /// </summary>
    public static string AudioTempoChain(double speedRatio)
    {
        var remaining = speedRatio;
        var stages = new List<double>();
        while (remaining < 0.5 - 1e-9)
        {
            stages.Add(0.5);
            remaining /= 0.5;
        }

        while (remaining > 2.0 + 1e-9)
        {
            stages.Add(2.0);
            remaining /= 2.0;
        }

        stages.Add(remaining);
        return string.Join(',', stages.Select(stage =>
            "atempo=" + stage.ToString("0.########", CultureInfo.InvariantCulture)));
    }
}
