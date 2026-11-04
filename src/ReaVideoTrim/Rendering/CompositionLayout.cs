namespace ReaVideoTrim.Rendering;

/// <summary>Where one source lands inside the output canvas, in integer canvas pixels.</summary>
public readonly record struct LayerPlacement(int Width, int Height, int X, int Y)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    /// <summary>True when the layer covers the whole canvas (no transparent margin).</summary>
    public bool Fills(int canvasWidth, int canvasHeight) =>
        Width == canvasWidth && Height == canvasHeight && X == 0 && Y == 0;
}

/// <summary>
/// The single compositing specification: how a source of one size is placed inside the canvas.
///
/// Both the export graph and the program monitor call <see cref="Fit"/>, so a preview cannot invent a
/// different geometry from the one the renderer is told to use. The filter chain no longer contains
/// `force_original_aspect_ratio`: the graph receives the numbers computed here, and the monitor draws
/// into exactly those rectangles. Anything outside a layer's rectangle stays transparent in the graph
/// and untouched on the canvas, which is what lets a lower track show through letterbox margins.
///
/// Rounding reproduces what ffmpeg's `force_original_aspect_ratio=decrease:force_divisible_by=2` did
/// before this file existed (measured against ffmpeg for the sizes in the layout table test): the
/// fitted dimension is rounded to the nearest even number, midpoints upward, and if that rounding
/// would push the layer outside the canvas the other dimension becomes the limiting one.
/// </summary>
public static class CompositionLayout
{
    /// <summary>
    /// Placement for a <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> source on the
    /// canvas. A source larger than the canvas is scaled down; a smaller one is still scaled up to
    /// fill the largest fitting area, matching the exporter's behaviour.
    /// </summary>
    public static LayerPlacement Fit(int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight)
    {
        if (canvasWidth < 2 || canvasHeight < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(canvasWidth), "the canvas must be at least 2 x 2");
        }

        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            // A probe that could not read a size must not produce a division by zero; a 2 x 2 layer is
            // visibly wrong in a screenshot, which is the point.
            return new LayerPlacement(2, 2, (canvasWidth - 2) / 2, (canvasHeight - 2) / 2);
        }

        var canvas = EvenDown(canvasWidth, canvasHeight);

        // Compare aspects by cross-multiplication: 854x480 vs 1920x1080 must not depend on a double.
        var sourceWider = (Int128)sourceWidth * canvas.Height >= (Int128)sourceHeight * canvas.Width;

        int width, height;
        if (sourceWider)
        {
            width = canvas.Width;
            height = EvenRound((Int128)canvas.Width * sourceHeight, sourceWidth);
            if (height > canvas.Height)
            {
                height = canvas.Height;
                width = EvenRound((Int128)canvas.Height * sourceWidth, sourceHeight);
            }
        }
        else
        {
            height = canvas.Height;
            width = EvenRound((Int128)canvas.Height * sourceWidth, sourceHeight);
            if (width > canvas.Width)
            {
                width = canvas.Width;
                height = EvenRound((Int128)canvas.Width * sourceHeight, sourceWidth);
            }
        }

        width = Math.Clamp(width, 2, canvas.Width);
        height = Math.Clamp(height, 2, canvas.Height);

        return new LayerPlacement(width, height, (canvas.Width - width) / 2, (canvas.Height - height) / 2);
    }

    /// <summary>Nearest even multiple of <c>numerator / denominator</c>, midpoints rounding upward.</summary>
    public static int EvenRound(Int128 numerator, Int128 denominator)
    {
        if (denominator <= 0 || numerator <= 0)
        {
            return 2;
        }

        // x = numerator/denominator; we want 2 * round_half_up(x / 2), i.e. the nearest even value.
        var twice = denominator * 2;
        var k = numerator / twice;
        var remainder = numerator % twice;
        if (remainder * 2 >= twice)
        {
            k++;
        }

        return (int)(k * 2);
    }

    /// <summary>The largest even size not exceeding the request, so a pad offset stays whole.</summary>
    public static (int Width, int Height) EvenDown(int width, int height) =>
        (Math.Max(2, width - width % 2), Math.Max(2, height - height % 2));

    /// <summary>Even canvas dimensions after a uniform visual zoom.</summary>
    public static (int Width, int Height) TransformCanvasSize(int canvasWidth, int canvasHeight, double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        var width = Math.Max(2, (int)Math.Round(canvasWidth * scale / 2.0, MidpointRounding.AwayFromZero) * 2);
        var height = Math.Max(2, (int)Math.Round(canvasHeight * scale / 2.0, MidpointRounding.AwayFromZero) * 2);
        return (width, height);
    }

    /// <summary>The ffmpeg `pad` arguments for a placement, for diagnostics and tests.</summary>
    public static string PadArguments(LayerPlacement placement, int canvasWidth, int canvasHeight) =>
        $"pad={canvasWidth}:{canvasHeight}:{placement.X}:{placement.Y}:color=0x00000000";

    /// <summary>
    /// The largest even output box of the canvas's aspect that fits inside the given bounds, or the
    /// canvas itself when no bound is given. The monitor uses this to compose at the size it will
    /// actually draw: decoding 1920x1080 for a 700-pixel-wide pane costs four times the work for pixels
    /// nobody sees, and the composition is the same either way because every rectangle is scaled with
    /// <see cref="Scale"/>.
    /// </summary>
    public static (int Width, int Height) OutputSize(int canvasWidth, int canvasHeight, int? maxWidth, int? maxHeight)
    {
        if (maxWidth is null && maxHeight is null)
        {
            return (canvasWidth, canvasHeight);
        }

        var limitWidth = Math.Max(2, Math.Min(maxWidth ?? canvasWidth, canvasWidth));
        var limitHeight = Math.Max(2, Math.Min(maxHeight ?? canvasHeight, canvasHeight));
        var scale = Math.Min(limitWidth / (double)canvasWidth, limitHeight / (double)canvasHeight);
        if (scale >= 1)
        {
            return (canvasWidth, canvasHeight);
        }

        var width = EvenRound((Int128)(canvasWidth * scale * 1000), 1000);
        var height = EvenRound((Int128)(canvasHeight * scale * 1000), 1000);
        return (Math.Clamp(width, 2, canvasWidth), Math.Clamp(height, 2, canvasHeight));
    }

    /// <summary>Maps a canvas placement into a smaller output box, keeping the rectangles proportional.</summary>
    public static LayerPlacement Scale(LayerPlacement placement, int canvasWidth, int canvasHeight, int outputWidth, int outputHeight)
    {
        if (outputWidth == canvasWidth && outputHeight == canvasHeight)
        {
            return placement;
        }

        var x = (int)Math.Round(placement.X * (double)outputWidth / canvasWidth);
        var y = (int)Math.Round(placement.Y * (double)outputHeight / canvasHeight);
        var width = (int)Math.Round(placement.Width * (double)outputWidth / canvasWidth);
        var height = (int)Math.Round(placement.Height * (double)outputHeight / canvasHeight);

        width = Math.Clamp(width, 2, outputWidth);
        height = Math.Clamp(height, 2, outputHeight);
        return new LayerPlacement(width, height,
            Math.Clamp(x, 0, outputWidth - width), Math.Clamp(y, 0, outputHeight - height));
    }
}
