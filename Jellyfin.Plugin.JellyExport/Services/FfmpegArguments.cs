using System.Globalization;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.JellyExport.Services;

/// <summary>A text subtitle (SRT, ASS, ...) rendered by libass.</summary>
public sealed record TextSubtitle(string Path, string? Charset = null, string? FontsDirectory = null);

/// <summary>A bitmap subtitle (PGS, VobSub, DVB) laid over the picture.</summary>
/// <param name="StreamIndex">ffmpeg stream index inside the file that holds the subtitle.</param>
/// <param name="ExternalPath">The subtitle file, or null if the track is inside the video file.</param>
/// <param name="StartOffset">Start time of the external file, which ffmpeg would otherwise subtract.</param>
public sealed record GraphicalSubtitle(int StreamIndex, string? ExternalPath = null, int? Width = null, int? Height = null, double? StartOffset = null);

/// <summary>Everything needed to build one ffmpeg call. Stream indices are ffmpeg's, not Jellyfin's.</summary>
public sealed record ExportSpec
{
    public required string InputPath { get; init; }

    public required string OutputPath { get; init; }

    public required VideoEncoder Encoder { get; init; }

    public required int Quality { get; init; }

    /// <summary>Gets the target video bit rate, which replaces <see cref="Quality"/>.</summary>
    public int? Bitrate { get; init; }

    public required int VideoIndex { get; init; }

    public required (int Width, int Height) Size { get; init; }

    /// <summary>Gets a value indicating whether the picture must be scaled to <see cref="Size"/>.</summary>
    public bool Scale { get; init; }

    public bool Deinterlace { get; init; }

    /// <summary>Gets a value indicating whether the source is HDR and gets tone mapped to SDR.</summary>
    public bool ToneMap { get; init; }

    /// <summary>Gets a value indicating whether the source is HDR and the export stays HDR.</summary>
    public bool KeepHdr { get; init; }

    public string? ColorTransfer { get; init; }

    public float? FrameRate { get; init; }

    public int? AudioIndex { get; init; }

    public string? ExternalAudioPath { get; init; }

    public AudioFormat AudioFormat { get; init; }

    public int? AudioChannels { get; init; }

    public TextSubtitle? Text { get; init; }

    public GraphicalSubtitle? Graphical { get; init; }
}

public static class FfmpegArguments
{
    /// <summary>Selects the Intel GPU the same way Jellyfin does for Quick Sync.</summary>
    public static IReadOnlyList<string> Device(string? qsvDevice, bool windows, Func<string, bool> fileExists)
    {
        if (windows)
        {
            var d3d = int.TryParse(qsvDevice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                ? Invariant($"d3d11va=dx11:{index}")
                : "d3d11va=dx11:,vendor=0x8086";
            return ["-init_hw_device", d3d, "-init_hw_device", "qsv=qs@dx11", "-filter_hw_device", "qs"];
        }

        var node = !string.IsNullOrEmpty(qsvDevice) && fileExists(qsvDevice) ? qsvDevice : ",vendor_id=0x8086";
        return ["-init_hw_device", $"vaapi=va:{node},driver=iHD", "-init_hw_device", "qsv=qs@va", "-filter_hw_device", "qs"];
    }

    public static IReadOnlyList<string> Build(ExportSpec spec, IReadOnlyList<string> device)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "warning", "-nostats", "-progress", "pipe:1" };
        args.AddRange(device);

        var graphical = spec.Graphical;
        if (graphical is { ExternalPath: null })
        {
            AddCanvasSize(args, graphical);
        }

        args.AddRange(["-i", "file:" + spec.InputPath]);
        var inputs = 1;

        var subtitleInput = 0;
        if (graphical?.ExternalPath is not null)
        {
            if (graphical.StartOffset is { } offset && offset != 0)
            {
                args.AddRange(["-itsoffset", offset.ToString("0.######", CultureInfo.InvariantCulture)]);
            }

            AddCanvasSize(args, graphical);
            args.AddRange(["-i", "file:" + graphical.ExternalPath]);
            subtitleInput = inputs++;
        }

        var audioInput = 0;
        if (spec.AudioIndex is not null && spec.ExternalAudioPath is not null)
        {
            args.AddRange(["-i", "file:" + spec.ExternalAudioPath]);
            audioInput = inputs;
        }

        args.AddRange(["-filter_complex", Filter(spec, subtitleInput), "-map", "[v]"]);

        if (spec.AudioIndex is { } audio)
        {
            args.AddRange(["-map", Invariant($"{audioInput}:{audio}")]);
        }

        // veryslow is Quick Sync's best quality preset (target usage 1). Color range, color tags and frame rate are not
        // set anywhere, so they stay as the source has them.
        // 7 B-frames instead of the driver's 3 or 4 measured 0.4 to 0.7 dB better at the same size with all three codecs.
        // More refs, longer keyframe distances, a higher peak or a bigger buffer gained next to nothing on top.
        args.AddRange(["-c:v", spec.Encoder.Id, "-preset", "veryslow", "-bf", "7"]);
        // Without a peak rate hevc_qsv gave up with "Invalid FrameType:0" near the end of a video. A peak equal to the
        // target would select constant bitrate instead of variable.
        args.AddRange(spec.Bitrate is { } bitrate
            ? ["-b:v", Invariant($"{bitrate}"), "-maxrate", Invariant($"{bitrate * 2L}"), "-bufsize", Invariant($"{bitrate * 4L}")]
            : ["-global_quality", Invariant($"{spec.Quality}")]);
        if (spec.Encoder == VideoEncoder.Hevc)
        {
            args.AddRange(["-tag:v", "hvc1"]); // without it Apple players refuse the file
        }

        if (spec.AudioIndex is not null)
        {
            args.AddRange(Audio(spec.AudioFormat, spec.AudioChannels));
        }

        args.AddRange(["-movflags", "+faststart", spec.OutputPath]);
        return args;
    }

    private static IEnumerable<string> Audio(AudioFormat format, int? channels)
    {
        if (format == AudioFormat.Copy)
        {
            return ["-c:a", "copy"];
        }

        // 5.1 is the most AC3 can hold. Asking for it also avoids AAC's rarely supported 5.1(side) layout.
        var surround = channels >= 5;
        var count = surround ? 6 : channels ?? 2;
        List<string> args = format == AudioFormat.Ac3
            ? ["-c:a", "ac3", "-b:a", "640k"]
            : ["-c:a", "aac", "-b:a", Invariant($"{count * (count <= 2 ? 160 : 128)}k")];
        if (surround)
        {
            args.AddRange(["-ac", "6"]);
        }

        return args;
    }

    private static string Filter(ExportSpec spec, int subtitleInput)
    {
        var format = spec.Encoder.TenBit ? "yuv420p10" : "yuv420p";
        var hlg = string.Equals(spec.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase);
        var chain = new List<string>();

        if (spec.ToneMap || spec.KeepHdr)
        {
            var transfer = hlg ? "arib-std-b67" : "smpte2084";
            chain.Add($"setparams=color_primaries=bt2020:color_trc={transfer}:colorspace=bt2020nc");
        }

        if (spec.Deinterlace)
        {
            chain.Add("bwdif=mode=send_frame"); // the default would double the frame rate
        }

        if (spec.Scale)
        {
            chain.Add(Invariant($"scale={spec.Size.Width}:{spec.Size.Height}:flags=lanczos")); // 6x6 taps instead of bicubic
        }

        if (spec.ToneMap)
        {
            chain.Add($"tonemapx=tonemap=bt2390:desat=0:peak=100:t=bt709:m=bt709:p=bt709:format={format}");
        }

        chain.Add("format=" + format);

        string? subtitles = null;
        if (spec.Text is { } text)
        {
            subtitles = "subtitles=f=" + Quote(text.Path);
            if (!string.IsNullOrEmpty(text.Charset))
            {
                subtitles += ":charenc=" + text.Charset;
            }

            if (!string.IsNullOrEmpty(text.FontsDirectory))
            {
                subtitles += ":fontsdir=" + Quote(text.FontsDirectory);
            }

            if (!spec.KeepHdr)
            {
                chain.Add(subtitles);
            }
        }

        var main = Invariant($"[0:{spec.VideoIndex}]") + string.Join(',', chain);
        var overlayFormat = spec.Encoder.TenBit ? "yuv420p10" : "yuv420";

        // Full white would be peak brightness in HDR, so subtitles are lowered to SDR white (203 nits in PQ, 75 % in HLG).
        // shortcut: fixed level and no conversion to BT.2020 primaries, colored subtitles look a bit stronger.
        var white = hlg ? 0.75 : 0.58;
        const string ToHdrLayer = "scale=out_color_matrix=bt2020nc:out_range=tv,format=yuva420p10le";

        if (spec.KeepHdr && subtitles is not null)
        {
            // libass cannot draw dimmed, so it draws on a transparent layer that is dimmed and laid over the picture.
            // unpremultiply + straight alpha: overlay's premultiplied mode is broken for 10 bit.
            var rate = spec.FrameRate is > 0 ? spec.FrameRate.Value : 25;
            return $"{main}[m];"
                + Invariant($"color=c=black@0.0:s={spec.Size.Width}x{spec.Size.Height}:r={rate},format=rgba,")
                + subtitles
                + Invariant($":alpha=1,unpremultiply=inplace=1,lutrgb=r=val*{white}:g=val*{white}:b=val*{white},{ToHdrLayer}[s];")
                + $"[m][s]overlay=shortest=1:format={overlayFormat},format={spec.Encoder.PixelFormat}[v]";
        }

        if (spec.Graphical is not { } graphical)
        {
            return $"{main},format={spec.Encoder.PixelFormat}[v]";
        }

        var prepare = EncodingHelper.GetGraphicalSubPreProcessFilters(
            spec.Size.Width, spec.Size.Height, graphical.Width, graphical.Height, null, null, null, null)
            .Replace("fast_bilinear", "lanczos", StringComparison.Ordinal); // Jellyfin's helper scales for speed
        if (spec.KeepHdr)
        {
            // Capped instead of scaled: subtitles already mastered for HDR are dim and stay as they are.
            var cap = (int)Math.Round(white * 255);
            prepare += Invariant($",format=rgba,lutrgb=r='min(val,{cap})':g='min(val,{cap})':b='min(val,{cap})',{ToHdrLayer}");
        }

        return $"{main}[m];"
            + Invariant($"[{subtitleInput}:{graphical.StreamIndex}]") + $"{prepare}[s];"
            + $"[m][s]overlay=eof_action=pass:repeatlast=0:format={overlayFormat},format={spec.Encoder.PixelFormat}[v]";
    }

    private static void AddCanvasSize(List<string> args, GraphicalSubtitle subtitle)
    {
        if (subtitle is { Width: > 0, Height: > 0 })
        {
            args.AddRange(["-canvas_size", Invariant($"{subtitle.Width}x{subtitle.Height}")]);
        }
    }

    // Two ffmpeg levels: the option value (':' and '\'') and the filter graph (single quoted).
    private static string Quote(string path) =>
        "'" + path.Replace('\\', '/').Replace(":", "\\:", StringComparison.Ordinal).Replace("'", "'\\\\\\''", StringComparison.Ordinal) + "'";

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
