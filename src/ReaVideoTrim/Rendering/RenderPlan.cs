using System.Globalization;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Rendering;

/// <summary>One ffmpeg input: a clip read from a source offset for the length of one segment.</summary>
public sealed record LaneInput(
    int InputIndex,
    string ClipId,
    string AssetId,
    string AssetPath,
    int TrackIndex,
    long SourceOffsetUs,
    long ReadUs,
    bool IsVideo,
    bool IsAudio,
    bool HasAudio,
    LayerPlacement? Placement = null,
    double Scale = 1.0,
    double Opacity = 1.0,
    double RotationDegrees = 0.0,
    double SpeedRatio = 1.0,
    double Volume = 1.0,
    double Pan = 0.0,
    long FadeInDurationUs = 0,
    long FadeOutDurationUs = 0,
    long ClipTimelineDurationUs = 0,
    long ClipTimelineOffsetUs = 0);

/// <summary>One rendered run: exactly <see cref="FrameCount"/> video frames and one audio stream.</summary>
public sealed record RenderSegment(
    int Index,
    long StartUs,
    long EndUs,
    int StartFrame,
    int EndFrame,
    bool IsGap,
    IReadOnlyList<LaneInput> VideoLanes,
    IReadOnlyList<LaneInput> AudioLanes)
{
    public int FrameCount => EndFrame - StartFrame;

    public long DurationUs => EndUs - StartUs;
}

/// <summary>
/// Which half of the graph a plan builds. The timeline rules are shared; a demand for the preview's
/// audio must not grow a second, subtly different mixer beside the export's.
/// </summary>
public enum RenderPlanMode
{
    /// <summary>Video and audio, as an export needs.</summary>
    Full = 0,

    /// <summary>One still frame: the compositing graph without audio, for preview and comparisons.</summary>
    FrameOnly,

    /// <summary>
    /// A run of frames from one timeline position, as raw BGRA on stdout: the program monitor's
    /// playback path. It is the export's graph - same segments, same placements, same compositing
    /// order - so what plays is what renders, and it is one process for the whole run instead of one
    /// decode per layer per frame.
    /// </summary>
    PreviewRange,

    /// <summary>Audio only, for preview playback: the same lanes and mixdown, no video filters.</summary>
    AudioOnly,
}

public sealed class RenderPlan
{
    public List<string> Arguments { get; } = new();

    public string FilterComplex { get; set; } = string.Empty;

    public List<LaneInput> Inputs { get; } = new();

    public List<RenderSegment> Segments { get; } = new();

    public long TotalFrames { get; set; }

    public long DurationUs { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    public int FpsNum { get; set; }

    public int FpsDen { get; set; } = 1;

    public double Fps => FpsDen > 0 ? (double)FpsNum / FpsDen : 0;

    public string CommandLine => "\"" + FfmpegLocator.FfmpegPath + "\" " + string.Join(' ', Arguments.Select(Quote));

    public static string Quote(string value) => value.Contains(' ') || value.Contains('"')
        ? "\"" + value.Replace("\"", "\\\"") + "\""
        : value;
}

/// <summary>
/// Turns a project into one deterministic ffmpeg invocation.
///
/// The graph is built per *segment* (a run of frames with a constant composition), and every segment
/// produces exactly its frame count before concat places it. That is what makes cuts frame-accurate:
/// there is no timeline offset arithmetic inside a filter chain, no `enable` expression in seconds,
/// and no float rounding at a boundary - position comes from concat order and from the integer frame
/// counts the evaluator produced.
///
/// Video completeness: each lane is scaled to fit inside the canvas, padded with *transparent* pixels
/// (so a smaller clip reveals the layers beneath rather than punching black bars), and trimmed or
/// cloned to exactly the segment's frame count. A black base sits underneath, so black appears only
/// where nothing contributes.
///
/// Audio: lanes are trimmed, resampled to 48 kHz stereo, given 5 ms fades to avoid clicks, summed with
/// amix (normalize=0, so a single clip keeps its level), limited, and cut to the exact segment length.
/// A segment with no audible lane gets real silence, not a reused buffer.
/// </summary>
public static class RenderPlanBuilder
{
    public const int DefaultAudioSampleRate = 48_000;

    /// <summary>Beyond this many segments the single-invocation graph becomes impractical.</summary>
    public const int MaxSegments = 300;

    private const double AudioFadeSeconds = 0.005;

    public static ProjectFile WithCanvas(ProjectFile project, int? width, int? height, int? fpsNum, int? fpsDen)
    {
        if (width is null && height is null && fpsNum is null)
        {
            return project;
        }

        var canvas = project.Canvas with
        {
            Width = width ?? project.Canvas.Width,
            Height = height ?? project.Canvas.Height,
            FpsNum = fpsNum ?? project.Canvas.FpsNum,
            FpsDen = fpsDen ?? project.Canvas.FpsDen,
        };

        return new ProjectFile
        {
            SchemaVersion = project.SchemaVersion,
            Id = project.Id,
            Name = project.Name,
            CreatedUtcUs = project.CreatedUtcUs,
            ModifiedUtcUs = project.ModifiedUtcUs,
            Canvas = canvas,
            Assets = project.Assets,
            Tracks = project.Tracks,
        };
    }

    /// <summary>Builds the full-sequence plan. Throws <see cref="RenderPlanException"/> on refusals.</summary>
    public static RenderPlan Build(ProjectFile project, ExportRequest request)
    {
        var errors = ProjectValidator.Validate(project).Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new RenderPlanException("invalid_project",
                "the project is not valid, so it cannot be rendered: " + string.Join("; ", errors.Select(e => e.Message)));
        }

        var missing = SequenceEvaluator.MissingMedia(project);
        if (missing.Count > 0)
        {
            throw new RenderPlanException("media_missing", string.Join("; ", missing.Select(m => m.Message)));
        }

        var totalFrames = SequenceEvaluator.TotalFrames(project);
        if (totalFrames <= 0)
        {
            throw new RenderPlanException("empty_timeline", "the timeline has no whole frames to render");
        }

        var segments = SequenceEvaluator.Segments(project);
        if (segments.Count > MaxSegments)
        {
            throw new RenderPlanException("too_many_segments",
                $"this timeline needs {segments.Count} render segments; this build renders at most {MaxSegments}. " +
                "Split it into shorter projects or place fewer clips.");
        }

        return BuildFromSegments(project, segments, totalFrames, request, RenderPlanMode.Full);
    }

    /// <summary>
    /// The audio half of the export graph on its own, written as PCM WAV. Preview playback renders the
    /// whole sequence's audio with this and plays the file, so what is heard is the mixdown the export
    /// produces - muted tracks excluded, gaps silent, each clip read from its own source offset.
    /// </summary>
    public static RenderPlan BuildAudio(ProjectFile project, ExportRequest request)
    {
        var errors = ProjectValidator.Validate(project).Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new RenderPlanException("invalid_project",
                "the project is not valid, so its audio cannot be prepared: " + string.Join("; ", errors.Select(e => e.Message)));
        }

        var missing = SequenceEvaluator.MissingMedia(project);
        if (missing.Count > 0)
        {
            throw new RenderPlanException("media_missing", string.Join("; ", missing.Select(m => m.Message)));
        }

        var totalFrames = SequenceEvaluator.TotalFrames(project);
        if (totalFrames <= 0)
        {
            throw new RenderPlanException("empty_timeline", "the timeline has no whole frames to render");
        }

        var segments = SequenceEvaluator.Segments(project);
        if (segments.Count > MaxSegments)
        {
            throw new RenderPlanException("too_many_segments",
                $"this timeline needs {segments.Count} render segments; this build renders at most {MaxSegments}.");
        }

        return BuildFromSegments(project, segments, totalFrames, request, RenderPlanMode.AudioOnly);
    }

    /// <summary>A single frame, composited exactly like the export, for frame comparisons and preview.</summary>
    public static RenderPlan BuildFrame(ProjectFile project, long frameIndex, ExportRequest request)
    {
        var canvas = project.Canvas;
        var totalFrames = SequenceEvaluator.TotalFrames(project);
        if (frameIndex < 0 || frameIndex >= totalFrames)
        {
            throw new RenderPlanException("frame_out_of_range",
                $"frame {frameIndex} is outside the sequence (0..{totalFrames - 1})");
        }

        var atUs = SequenceEvaluator.FrameStartUs(frameIndex, canvas);
        var composition = SequenceEvaluator.Evaluate(project, atUs);
        var segment = new TimelineSegment(atUs, SequenceEvaluator.FrameStartUs(frameIndex + 1, canvas),
            (int)frameIndex, (int)frameIndex + 1, composition.VideoLayers, composition.AudioLayers);

        return BuildFromSegments(project, new List<TimelineSegment> { segment }, 1, request, RenderPlanMode.FrameOnly);
    }

    /// <summary>
    /// The graph for a run of frames starting at <paramref name="startFrame"/>, at a chosen output size.
    ///
    /// This is the export graph, narrowed: the segments from the start frame onward, with the first one
    /// trimmed to the playhead, and the whole chain written as raw BGRA instead of encoded frames. The
    /// decode is then a single sequential process - measured at roughly 90 fps for two 1080p layers into
    /// a 1920x1080 pipe, against about 5 fps for a seek and decode per layer per frame - with the
    /// composition decided by the same code as the export rather than by a second compositor.
    /// </summary>
    public static RenderPlan BuildPreviewRange(ProjectFile project, long startFrame, int? maxFrames, int width, int height)
    {
        var canvas = project.Canvas;
        var totalFrames = SequenceEvaluator.TotalFrames(project);
        if (startFrame < 0 || startFrame >= totalFrames)
        {
            throw new RenderPlanException("frame_out_of_range",
                $"frame {startFrame} is outside the sequence (0..{totalFrames - 1})");
        }

        var frameUs = FrameUs(canvas);
        var segments = SequenceEvaluator.Segments(project);
        if (segments.Count > MaxSegments)
        {
            throw new RenderPlanException("too_many_segments",
                $"this timeline needs {segments.Count} render segments; this build previews at most {MaxSegments}.");
        }

        var range = new List<TimelineSegment>();
        var remaining = maxFrames is { } cap ? Math.Min(cap, (int)(totalFrames - startFrame)) : (int)(totalFrames - startFrame);
        var skipInFirst = 0;
        var index = (int)startFrame;
        foreach (var segment in segments)
        {
            if (remaining <= 0)
            {
                break;
            }

            if (segment.EndFrame <= startFrame)
            {
                continue;
            }

            var skip = Math.Max(0, (int)(startFrame - segment.StartFrame));
            var take = Math.Min(segment.FrameCount - skip, remaining);
            if (take <= 0)
            {
                continue;
            }

            // The frames before the playhead are dropped by *frame count* inside the graph, not by
            // moving the input seek earlier. Shifting the seek time was measurably wrong: for a source
            // whose frame rate differs from the canvas (the 480x640 portrait is 25 fps on a 30 fps
            // timeline) the fps conversion then starts from a different phase, and a moving pattern in
            // that layer landed about one source frame away from where the export puts it - 27 dB
            // against the export instead of 40, with the layer's edges still in the right place.
            // Counting frames keeps the range identical to the export from the first frame onward.
            if (range.Count == 0)
            {
                skipInFirst = skip;
            }

            range.Add(new TimelineSegment(segment.StartUs, segment.EndUs, segment.StartFrame, segment.EndFrame,
                segment.VideoLayers, Array.Empty<ActiveLayer>()));
            index = segment.EndFrame;
            remaining -= take;
        }

        if (range.Count == 0)
        {
            throw new RenderPlanException("empty_range", "no frames were left to preview from that position");
        }

        // The run ends at the last frame asked for, so the graph does not decode past it.
        var trimmed = new List<TimelineSegment>(range);
        if (remaining > 0)
        {
            var last = trimmed[^1];
            var keep = last.FrameCount - remaining;
            trimmed[^1] = last with { EndFrame = last.StartFrame + keep, EndUs = last.StartUs + keep * frameUs };
        }

        var sized = WithCanvas(project, width, height, null, null);
        var plan = BuildFromSegments(sized, trimmed, trimmed.Sum(s => (long)s.FrameCount), new ExportRequest(),
            RenderPlanMode.PreviewRange, skipInFirst);
        return plan;
    }

    private static RenderPlan BuildFromSegments(
        ProjectFile project, List<TimelineSegment> segments, long totalFrames, ExportRequest request, RenderPlanMode mode,
        int skipInFirstSegment = 0)
    {
        var frameOnly = mode == RenderPlanMode.FrameOnly;
        var audioOnly = mode == RenderPlanMode.AudioOnly;
        var previewRange = mode == RenderPlanMode.PreviewRange;
        // A still frame and a preview run both carry video only; asking concat for an audio output
        // nothing is mapped to makes ffmpeg reject the graph.
        var videoOnly = frameOnly || previewRange;
        var wanted = !audioOnly;
        var canvas = project.Canvas;
        var assets = project.Assets.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var plan = new RenderPlan
        {
            TotalFrames = totalFrames,
            DurationUs = SequenceEvaluator.FrameStartUs(totalFrames, canvas),
            Width = canvas.Width,
            Height = canvas.Height,
            FpsNum = canvas.FpsNum,
            FpsDen = canvas.FpsDen,
        };

        var filters = new List<string>();
        var inputIndex = 0;
        var ci = CultureInfo.InvariantCulture;
        var videoLabels = new List<string>();
        var audioLabels = new List<string>();

        foreach (var sourceSegment in segments)
        {
            var segmentIndex = plan.Segments.Count;
            var frameCount = sourceSegment.FrameCount;
            if (frameCount <= 0)
            {
                continue;
            }

            var segmentDurationUs = sourceSegment.EndUs - sourceSegment.StartUs;
            var segmentSeconds = segmentDurationUs / 1_000_000.0;

            // Inputs: one per contributing lane, read from the segment's source offset.
            var videoLanes = new List<LaneInput>();
            foreach (var layer in wanted
                ? sourceSegment.VideoLayers.OrderBy(l => l.Track.Index).ThenBy(l => l.Clip.Id, StringComparer.Ordinal)
                : Enumerable.Empty<ActiveLayer>())
            {
                if (!assets.TryGetValue(layer.Clip.AssetId, out var asset))
                {
                    throw new RenderPlanException("unknown_asset", $"clip '{layer.Clip.Id}' references unknown asset '{layer.Clip.AssetId}'");
                }

                var offset = layer.SourceTimeUs;
                var readUs = SourceReadUs(segmentDurationUs, layer.Clip.SpeedRatio, asset.DurationUs - offset, canvas);
                var placement = asset.Width > 0 && asset.Height > 0
                    ? CompositionLayout.Fit(asset.Width, asset.Height, canvas.Width, canvas.Height)
                    : (LayerPlacement?)null;
                var lane = new LaneInput(inputIndex, layer.Clip.Id, asset.Id, asset.Path, layer.Track.Index,
                    offset, readUs, IsVideo: true, IsAudio: false, HasAudio: asset.HasAudio, Placement: placement,
                    Scale: layer.Scale, Opacity: layer.Opacity, RotationDegrees: layer.RotationDegrees,
                    SpeedRatio: layer.Clip.SpeedRatio, Volume: layer.Clip.Volume, Pan: layer.Clip.Pan,
                    FadeInDurationUs: layer.Clip.FadeInDurationUs, FadeOutDurationUs: layer.Clip.FadeOutDurationUs,
                    ClipTimelineDurationUs: layer.Clip.TimelineDurationUs,
                    ClipTimelineOffsetUs: sourceSegment.StartUs - layer.Clip.TimelineStartUs);
                videoLanes.Add(lane);
                plan.Inputs.Add(lane);
                AddInput(plan, offset, readUs, asset.Path);
                inputIndex++;
            }

            // A still frame has no audio stream at all. Building the audio half of the graph and then
            // not mapping it makes ffmpeg reject the graph ("concat has output 1 (aout) unconnected"),
            // so the frame path builds a video-only graph instead of an export graph with a dangling
            // output.
            var audioLanes = new List<LaneInput>();
            foreach (var layer in videoOnly
                ? Enumerable.Empty<ActiveLayer>()
                : sourceSegment.AudioLayers.OrderBy(l => l.Track.Index).ThenBy(l => l.Clip.Id, StringComparer.Ordinal))
            {
                if (!assets.TryGetValue(layer.Clip.AssetId, out var asset))
                {
                    throw new RenderPlanException("unknown_asset", $"clip '{layer.Clip.Id}' references unknown asset '{layer.Clip.AssetId}'");
                }

                // A lane already added as video reuses that input's audio stream when the clip carries
                // audio; a standalone audio clip gets its own input. An audio-only plan has no video
                // inputs to reuse, so every lane reads its own.
                var existing = audioOnly ? null : videoLanes.FirstOrDefault(v => v.ClipId == layer.Clip.Id);
                if (existing is not null)
                {
                    audioLanes.Add(existing with { IsVideo = false, IsAudio = true });
                    continue;
                }


                var offset = layer.SourceTimeUs;
                var readUs = SourceReadUs(segmentDurationUs, layer.Clip.SpeedRatio, asset.DurationUs - offset, canvas);
                var lane = new LaneInput(inputIndex, layer.Clip.Id, asset.Id, asset.Path, layer.Track.Index,
                    offset, readUs, IsVideo: false, IsAudio: true, HasAudio: asset.HasAudio,
                    SpeedRatio: layer.Clip.SpeedRatio, Volume: layer.Clip.Volume, Pan: layer.Clip.Pan,
                    FadeInDurationUs: layer.Clip.FadeInDurationUs, FadeOutDurationUs: layer.Clip.FadeOutDurationUs,
                    ClipTimelineDurationUs: layer.Clip.TimelineDurationUs,
                    ClipTimelineOffsetUs: sourceSegment.StartUs - layer.Clip.TimelineStartUs);
                audioLanes.Add(lane);
                plan.Inputs.Add(lane);
                AddInput(plan, offset, readUs, asset.Path);
                inputIndex++;
            }

            // Black base for this segment. An audio-only plan has no video half at all, so it does not
            // spend an input on a black frame nobody maps.
            // Frames of the first segment that precede the playhead are skipped here. `trim` counts
            // frames, so the run starts on exactly the frame the playhead is on regardless of the
            // source's frame rate or where the decoder began.
            var skipFrames = plan.Segments.Count == 0 ? Math.Max(0, skipInFirstSegment) : 0;
            var frameTrim = skipFrames > 0
                ? string.Format(ci, "trim=start_frame={0}:end_frame={1}", skipFrames, skipFrames + frameCount)
                : $"trim=end_frame={frameCount}";
            var laneFrameTrim = skipFrames > 0 ? frameTrim : $"trim=end_frame={frameCount}";

            var current = string.Empty;
            if (wanted)
            {
                AddColorInput(plan, canvas, segmentDurationUs);
                var baseInput = inputIndex;
                inputIndex++;
                filters.Add($"[{baseInput}:v]{frameTrim},setpts=PTS-STARTPTS[base{segmentIndex}]");

                current = $"base{segmentIndex}";
            }

            var laneIndex = 0;
            foreach (var lane in videoLanes)
            {
                var label = $"v{segmentIndex}_{laneIndex}";
                // The placement comes from CompositionLayout, the same function the program monitor
                // uses, so the graph and the preview cannot disagree about where a layer sits. The
                // explicit scale/pad numbers replace force_original_aspect_ratio, which computed the
                // same rectangle internally but could not be shared with the UI.
                var geometry = lane.Placement is { } placement
                    ? string.Format(ci, "scale={0}:{1},format=rgba,pad={2}:{3}:{4}:{5}:color=0x00000000,setsar=1",
                        placement.Width, placement.Height, plan.Width, plan.Height, placement.X, placement.Y)
                    // A probe that recorded no dimensions falls back to the old self-describing filter.
                    : string.Format(ci,
                        "scale={0}:{1}:force_original_aspect_ratio=decrease:force_divisible_by=2," +
                        "format=rgba,pad={0}:{1}:(ow-iw)/2:(oh-ih)/2:color=0x00000000,setsar=1",
                        plan.Width, plan.Height);

                // Geometry first creates an RGBA canvas-sized layer. Zoom and rotation then operate
                // around that canvas centre, matching the still-frame compositor and keeping the
                // transparent letterbox area transparent above lower tracks.
                if (Math.Abs(lane.Scale - 1.0) > 1e-9)
                {
                    var (zoomWidth, zoomHeight) = CompositionLayout.TransformCanvasSize(plan.Width, plan.Height, lane.Scale);
                    geometry += string.Format(ci, ",scale={0}:{1}", zoomWidth, zoomHeight);
                    geometry += lane.Scale >= 1.0
                        ? string.Format(ci, ",crop={0}:{1}:(iw-ow)/2:(ih-oh)/2", plan.Width, plan.Height)
                        : string.Format(ci, ",pad={0}:{1}:(ow-iw)/2:(oh-ih)/2:color=0x00000000", plan.Width, plan.Height);
                }

                if (Math.Abs(lane.RotationDegrees) > 1e-9)
                {
                    geometry += string.Format(ci, ",rotate={0:0.########}:ow=iw:oh=ih:fillcolor=0x00000000",
                        lane.RotationDegrees * Math.PI / 180.0);
                }

                if (Math.Abs(lane.Opacity - 1.0) > 1e-9)
                {
                    geometry += string.Format(ci, ",colorchannelmixer=aa={0:0.########}", lane.Opacity);
                }

                // format=rgba must precede pad: padding with a transparent colour into a yuv frame
                // would silently become opaque black and hide the layer underneath.
                filters.Add(string.Format(ci,
                    "[{0}:v]setpts=PTS-STARTPTS,{3},{4},fps={1}/{2},{5}," +
                    "tpad=stop_mode=clone:stop_duration={6},trim=end_frame={7},setpts=PTS-STARTPTS[{8}]",
                    lane.InputIndex, plan.FpsNum, plan.FpsDen, geometry, SpeedRemapping.VideoSetPts(lane.SpeedRatio), laneFrameTrim,
                    (frameCount / plan.Fps).ToString("0.000000", ci), frameCount, label));

                var next = $"o{segmentIndex}_{laneIndex}";
                filters.Add($"[{current}][{label}]overlay=0:0:format=auto:shortest=0[{next}]");
                current = next;
                laneIndex++;
            }

            if (wanted)
            {
                var videoLabel = $"vseg{segmentIndex}";
                // The preview run leaves the graph as BGRA: it is read straight into a bitmap, and a
                // trip through yuv420p would cost a conversion and throw away the composite's alpha
                // handling for no benefit.
                filters.Add(previewRange
                    ? $"[{current}]format=bgra,trim=end_frame={frameCount},setpts=PTS-STARTPTS[{videoLabel}]"
                    : $"[{current}]format=yuv420p,trim=end_frame={frameCount},setpts=PTS-STARTPTS[{videoLabel}]");
                videoLabels.Add(videoLabel);
            }

            var audioLabel = $"aseg{segmentIndex}";
            if (videoOnly)
            {
                // nothing to build; the concat below carries video only
            }
            else if (audioLanes.Count == 0)
            {
                filters.Add(string.Format(ci,
                    "anullsrc=r={0}:cl=stereo,atrim=end={1},asetpts=PTS-STARTPTS[{2}]",
                    DefaultAudioSampleRate, segmentSeconds.ToString("0.000000", ci), audioLabel));
            }
            else
            {
                var laneLabels = new List<string>();
                var ai = 0;
                foreach (var lane in audioLanes)
                {
                    var label = $"a{segmentIndex}_{ai}";
                    var fades = AudioEffects.FadeChain(lane.FadeInDurationUs, lane.FadeOutDurationUs, lane.ClipTimelineDurationUs);
                    var shiftedClipClock = lane.ClipTimelineOffsetUs > 0
                        ? string.Format(ci, ",asetpts=PTS+{0}/TB", TimelineMath.ToSeconds(lane.ClipTimelineOffsetUs).ToString("0.000000", ci))
                        : string.Empty;
                    var fadeFilters = string.IsNullOrEmpty(fades) ? string.Empty : "," + fades;

                    filters.Add(string.Format(ci,
                        "[{0}:a]atrim=start=0:end={1},asetpts=PTS-STARTPTS,{2}{3},{4},{5}{6},asetpts=PTS-STARTPTS,aresample={7}," +
                        "aformat=sample_fmts=fltp:channel_layouts=stereo,atrim=end={8},asetpts=PTS-STARTPTS[{9}]",
                        lane.InputIndex, TimelineMath.ToSeconds(lane.ReadUs).ToString("0.000000", ci),
                        SpeedRemapping.AudioTempoChain(lane.SpeedRatio), shiftedClipClock, AudioEffects.Volume(lane.Volume),
                        AudioEffects.StereoPan(lane.Pan), fadeFilters, DefaultAudioSampleRate,
                        segmentSeconds.ToString("0.000000", ci), label));
                    laneLabels.Add(label);
                    ai++;
                }

                var inputs = string.Concat(laneLabels.Select(l => $"[{l}]"));
                filters.Add(string.Format(ci,
                    "{0}amix=inputs={1}:duration=longest:normalize=0:dropout_transition=0,alimiter=limit=0.95," +
                    "atrim=end={2},asetpts=PTS-STARTPTS[{3}]",
                    inputs, laneLabels.Count, segmentSeconds.ToString("0.000000", ci), audioLabel));
            }

            if (!videoOnly)
            {
                audioLabels.Add(audioLabel);
            }

            plan.Segments.Add(new RenderSegment(segmentIndex, sourceSegment.StartUs, sourceSegment.EndUs,
                sourceSegment.StartFrame, sourceSegment.EndFrame,
                !audioOnly && videoLanes.Count == 0, videoLanes, audioLanes));
        }

        if (plan.Segments.Count == 0)
        {
            throw new RenderPlanException("empty_timeline", "no renderable segments were produced");
        }

        var concatInputs = new System.Text.StringBuilder();
        var concatCount = audioOnly ? audioLabels.Count : videoLabels.Count;
        for (var i = 0; i < concatCount; i++)
        {
            if (!audioOnly)
            {
                concatInputs.Append($"[{videoLabels[i]}]");
            }

            if (!videoOnly)
            {
                concatInputs.Append($"[{audioLabels[i]}]");
            }
        }

        filters.Add(audioOnly
            ? $"{concatInputs}concat=n={concatCount}:v=0:a=1[aout]"
            : videoOnly
                ? $"{concatInputs}concat=n={concatCount}:v=1:a=0[vout]"
                : $"{concatInputs}concat=n={concatCount}:v=1:a=1[vout][aout]");
        plan.FilterComplex = string.Join(";", filters);

        // Deterministic argument order; nothing here depends on wall-clock time.
        var args = plan.Arguments;
        args.Add("-hide_banner");
        args.Add("-nostdin");
        args.Add("-y");
        args.Add("-filter_complex");
        args.Add(plan.FilterComplex);

        if (audioOnly)
        {
            // PCM WAV so preview playback needs no decoding and can seek by sample offset.
            args.Add("-map");
            args.Add("[aout]");
            args.Add("-c:a");
            args.Add("pcm_s16le");
            args.Add("-ar");
            args.Add(DefaultAudioSampleRate.ToString(ci));
            args.Add("-ac");
            args.Add("2");
            args.Add("-t");
            args.Add((plan.DurationUs / 1_000_000.0).ToString("0.000000", ci));
            args.Add("-f");
            args.Add("wav");
            args.Add("preview.wav"); // replaced by the caller with a real path
            return plan;
        }

        args.Add("-map");
        args.Add("[vout]");

        if (previewRange)
        {
            // Raw frames on stdout: the monitor reads them as they arrive, so a playback run costs one
            // process start instead of an encode, and no intermediate file is written.
            args.Add("-f");
            args.Add("rawvideo");
            args.Add("-pix_fmt");
            args.Add("bgra");
            args.Add("-");
            return plan;
        }

        if (frameOnly)
        {
            // A still frame shares the compositing graph with the export, so a frame grabbed for a
            // test or the preview is the frame the render produces - not an approximation of it.
            args.Add("-frames:v");
            args.Add("1");
            args.Add("-c:v");
            args.Add("png");
            args.Add("-pix_fmt");
            args.Add("rgb24");
            args.Add("-update");
            args.Add("1");
            args.Add("frame.png"); // replaced by the exporter with a real path
            return plan;
        }

        args.Add("-map");
        args.Add("[aout]");
        args.Add("-c:v");
        args.Add(request.VideoEncoder);
        if (!string.IsNullOrWhiteSpace(request.Preset))
        {
            args.Add("-preset");
            args.Add(request.Preset);
        }
        if (request.VideoBitrateKbps > 0)
        {
            args.Add("-b:v");
            args.Add(request.VideoBitrateKbps.ToString(ci) + "k");
            if (request.MaxVideoBitrateKbps > 0)
            {
                args.Add("-maxrate");
                args.Add(request.MaxVideoBitrateKbps.ToString(ci) + "k");
                args.Add("-bufsize");
                args.Add((request.MaxVideoBitrateKbps * 2).ToString(ci) + "k");
            }
        }
        else
        {
            args.Add("-crf");
            args.Add(request.Crf.ToString(ci));
        }
        args.Add("-pix_fmt");
        args.Add("yuv420p");
        args.Add("-r");
        args.Add($"{plan.FpsNum}/{plan.FpsDen}");
        // ffmpeg 9 removed -vsync; -fps_mode is its replacement.
        args.Add("-fps_mode");
        args.Add("cfr");
        args.Add("-frames:v");
        args.Add(totalFrames.ToString(ci));
        args.Add("-t");
        args.Add((plan.DurationUs / 1_000_000.0).ToString("0.000000", ci));
        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add(request.AudioBitrateKbps + "k");
        args.Add("-ar");
        args.Add(DefaultAudioSampleRate.ToString(ci));
        args.Add("-ac");
        args.Add("2");
        args.Add("-movflags");
        args.Add("+faststart");
        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add("output.mp4"); // replaced by the exporter with a real path

        return plan;
    }

    private static void AddInput(RenderPlan plan, long offsetUs, long readUs, string path)
    {
        var ci = CultureInfo.InvariantCulture;
        plan.Arguments.Add("-ss");
        plan.Arguments.Add((offsetUs / 1_000_000.0).ToString("0.000000", ci));
        plan.Arguments.Add("-t");
        plan.Arguments.Add((readUs / 1_000_000.0).ToString("0.000000", ci));
        plan.Arguments.Add("-i");
        plan.Arguments.Add(path);
    }

    /// <summary>
    /// ffmpeg reads source-time, while segments are expressed in timeline-time. Read enough source
    /// material for the mapped interval plus a small frame cushion for decoder boundaries.
    /// </summary>
    private static long SourceReadUs(long timelineDurationUs, double speedRatio, long sourceAvailableUs, CanvasSpec canvas)
    {
        var mapped = TimelineMath.TimelineOffsetToSourceUs(timelineDurationUs, speedRatio, long.MaxValue);
        var cushion = 2 * FrameUs(canvas);
        return Math.Min(Math.Max(0, sourceAvailableUs), Math.Max(1, mapped + cushion));
    }

    private static void AddColorInput(RenderPlan plan, CanvasSpec canvas, long durationUs)
    {
        var ci = CultureInfo.InvariantCulture;
        plan.Arguments.Add("-f");
        plan.Arguments.Add("lavfi");
        plan.Arguments.Add("-t");
        plan.Arguments.Add((durationUs / 1_000_000.0).ToString("0.000000", ci));
        plan.Arguments.Add("-i");
        plan.Arguments.Add($"color=c=black:s={canvas.Width}x{canvas.Height}:r={canvas.FpsNum}/{canvas.FpsDen}");
    }

    public static long FrameUs(CanvasSpec canvas) => TimelineMath.FrameDurationUs(canvas.FpsNum, canvas.FpsDen);
}

public sealed class RenderPlanException : Exception
{
    public RenderPlanException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>Requested output settings. Defaults match the single-clip exporter's quality.</summary>
public sealed class ExportRequest
{
    public int Crf { get; init; } = 20;

    public string Preset { get; init; } = "medium";

    public int AudioBitrateKbps { get; init; } = 192;

    /// <summary>Software or hardware H.264 encoder selected by the production export engine.</summary>
    public string VideoEncoder { get; init; } = "libx264";

    /// <summary>Optional average target. Zero preserves CRF quality-mode exports.</summary>
    public int VideoBitrateKbps { get; init; }

    /// <summary>Optional peak target used with bitrate mode.</summary>
    public int MaxVideoBitrateKbps { get; init; }

    public bool ValidateOutput { get; init; } = true;

    /// <summary>
    /// Keeps the fully validated sibling temporary file as the result.  This is for disposable,
    /// process-local preview caches only; user-facing exports always replace their requested path.
    /// </summary>
    public bool KeepValidatedTemporaryOutput { get; init; }
}
