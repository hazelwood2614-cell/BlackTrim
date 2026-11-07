using System.Globalization;

namespace ReaVideoTrim.Rendering;

/// <summary>Deterministic ffmpeg fragments for clip-local gain, stereo balance, and fades.</summary>
public static class AudioEffects
{
    public static string Volume(double volume) =>
        "volume=" + volume.ToString("0.########", CultureInfo.InvariantCulture);

    /// <summary>
    /// Balance retains each channel at centre and attenuates only the opposite side toward either
    /// extreme. The <c>pan</c> filter is available in the standard ffmpeg builds used by preview
    /// and export, unlike optional third-party stereo plugins.
    /// </summary>
    public static string StereoPan(double pan)
    {
        var left = Math.Clamp(1 + Math.Min(0, pan), 0, 1);
        var right = Math.Clamp(1 - Math.Max(0, pan), 0, 1);
        return string.Format(CultureInfo.InvariantCulture, "pan=stereo|c0={0:0.########}*c0|c1={1:0.########}*c1", left, right);
    }

    /// <summary>Fade filters are evaluated against the clip's timeline-local clock.</summary>
    public static string FadeChain(long fadeInUs, long fadeOutUs, long clipDurationUs)
    {
        var pieces = new List<string>();
        if (fadeInUs > 0)
        {
            pieces.Add(string.Format(CultureInfo.InvariantCulture, "afade=t=in:st=0:d={0:0.######}", fadeInUs / 1_000_000.0));
        }

        if (fadeOutUs > 0)
        {
            var start = Math.Max(0, clipDurationUs - fadeOutUs) / 1_000_000.0;
            pieces.Add(string.Format(CultureInfo.InvariantCulture, "afade=t=out:st={0:0.######}:d={1:0.######}", start, fadeOutUs / 1_000_000.0));
        }

        return string.Join(',', pieces);
    }
}
