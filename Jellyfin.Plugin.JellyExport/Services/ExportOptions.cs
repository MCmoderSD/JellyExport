using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyExport.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.JellyExport.Services;

public enum AudioFormat
{
    Aac,
    Ac3,
    Copy
}

public sealed record AudioOption(int Index, string Label, bool CanCopy, string Language);

public sealed record SubtitleOption(int Index, string Label, string Language, bool Forced);

/// <summary>A target size. Height 0 keeps the source size.</summary>
public sealed record ResolutionOption(int Height, string Label);

public sealed record EncoderOption(string Id, string Label, int Min, int Max, int Default);

/// <summary>Everything the dialog may offer. Requests are validated against the same object.</summary>
public sealed record ExportOptions(
    Guid ItemId,
    string MediaSourceId,
    string Name,
    int DefaultAudioIndex,
    int DefaultSubtitleIndex,
    bool IsHdr,
    IReadOnlyList<AudioOption> Audio,
    IReadOnlyList<SubtitleOption> Subtitles,
    IReadOnlyList<ResolutionOption> Resolutions,
    IReadOnlyList<EncoderOption> Encoders)
{
    /// <summary>Gets the bit rate of the source's picture, or null if Jellyfin does not know it.</summary>
    public int? VideoBitrate { get; init; }

    /// <summary>Audio codecs that can go into an MP4 unchanged.</summary>
    private static readonly string[] CopyableAudio = ["aac", "ac3", "eac3", "mp3", "opus", "flac", "alac"];

    // HDR with an HDR10 or HLG base layer. Dolby Vision profile 5 has none and would come out with wrong colors.
    private static readonly VideoRangeType[] KeepableHdr =
    [
        VideoRangeType.HDR10, VideoRangeType.HDR10Plus, VideoRangeType.HLG, VideoRangeType.DOVIWithHDR10,
        VideoRangeType.DOVIWithHDR10Plus, VideoRangeType.DOVIWithHLG, VideoRangeType.DOVIWithEL, VideoRangeType.DOVIWithELHDR10Plus
    ];

    private static readonly (int Width, int Height)[] Presets = [(1920, 1080), (1280, 720), (854, 480)];

    public static ExportOptions Build(
        Guid itemId,
        string name,
        MediaSourceInfo source,
        IEnumerable<VideoEncoder> workingEncoders,
        PluginConfiguration configuration,
        Func<string?, string>? languageName = null)
    {
        languageName ??= code => string.IsNullOrEmpty(code) ? "Unknown" : code;
        var video = source.VideoStream;
        var (width, height) = SourceSize(video);

        var audio = source.MediaStreams
            .Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => new AudioOption(
                s.Index, s.DisplayTitle, CopyableAudio.Contains(s.Codec, StringComparer.OrdinalIgnoreCase), languageName(s.Language)))
            .ToList();

        var subtitles = source.MediaStreams
            .Where(s => s.Type == MediaStreamType.Subtitle && CanBurnIn(s))
            .Select(s => new SubtitleOption(s.Index, s.DisplayTitle, languageName(s.Language), s.IsForced))
            .ToList();

        var (originalWidth, originalHeight) = OutputSize(width, height, 0);
        var resolutions = new List<ResolutionOption> { new(0, $"Original ({originalWidth}x{originalHeight})") };
        resolutions.AddRange(Presets
            .Where(p => width > p.Width || height > p.Height)
            .Select(p => new ResolutionOption(p.Height, $"{p.Height}p")));

        var encoders = workingEncoders
            .Where(e => e.Settings(configuration).Enabled)
            .Select(e =>
            {
                var settings = e.Settings(configuration);
                var min = Math.Clamp(settings.MinQuality, 1, 51);
                var max = Math.Clamp(settings.MaxQuality, min, 51);
                var label = video?.VideoRange != VideoRange.HDR ? e.Label
                    : KeepsHdr(video, e) ? e.Label + " - HDR"
                    : e.Label + " - converted to SDR";
                return new EncoderOption(e.Id, label, min, max, Math.Clamp(settings.DefaultQuality, min, max));
            })
            .ToList();

        return new ExportOptions(
            itemId,
            source.Id,
            name,
            audio.Any(a => a.Index == source.DefaultAudioStreamIndex) ? source.DefaultAudioStreamIndex!.Value : audio.FirstOrDefault()?.Index ?? -1,
            subtitles.Any(s => s.Index == source.DefaultSubtitleStreamIndex) ? source.DefaultSubtitleStreamIndex!.Value : -1,
            video?.VideoRange == VideoRange.HDR,
            audio,
            subtitles,
            resolutions,
            encoders)
        {
            VideoBitrate = SourceBitrate(video)
        };
    }

    // shortcut: Jellyfin's value, which it estimates for MKV files without statistics tags and then can count lossless
    // audio as video. Measure the video packets with ffprobe if such files matter.
    public static int? SourceBitrate(MediaStream? video) => video?.BitRate is > 0 ? video.BitRate : null;

    /// <summary>Returns why the request is not allowed, or null if every value is one of the offered ones.</summary>
    public string? Validate(ExportRequest request)
    {
        var encoder = Encoders.FirstOrDefault(e => e.Id == request.Encoder);
        if (encoder is null)
        {
            return "This codec is not available.";
        }

        if (request.Quality < encoder.Min || request.Quality > encoder.Max)
        {
            return $"Quality must be between {encoder.Min} and {encoder.Max}.";
        }

        if (request.OriginalBitrate && VideoBitrate is null)
        {
            return "The bitrate of this video is unknown. Choose CQ.";
        }

        if (Resolutions.All(r => r.Height != request.Height))
        {
            return "This resolution is not available.";
        }

        var audio = Audio.FirstOrDefault(a => a.Index == request.AudioIndex);
        if (audio is null && (Audio.Count > 0 || request.AudioIndex != -1))
        {
            return "This audio track does not exist.";
        }

        if (!Enum.IsDefined(request.AudioFormat))
        {
            return "This audio format is not available.";
        }

        if (request.AudioFormat == AudioFormat.Copy && audio is { CanCopy: false })
        {
            return "This audio track cannot be copied into an MP4 file.";
        }

        if (request.SubtitleIndex != -1 && Subtitles.All(s => s.Index != request.SubtitleIndex))
        {
            return "This subtitle track does not exist.";
        }

        return null;
    }

    public static bool KeepsHdr(MediaStream video, VideoEncoder encoder) =>
        encoder.TenBit && KeepableHdr.Contains(video.VideoRangeType);

    /// <summary>The picture size as displayed, i.e. after ffmpeg's automatic rotation.</summary>
    public static (int Width, int Height) SourceSize(MediaStream? video)
    {
        var width = video?.Width ?? 0;
        var height = video?.Height ?? 0;
        return Math.Abs(video?.Rotation ?? 0) == 90 ? (height, width) : (width, height);
    }

    /// <summary>Even output size that fits the preset's box without upscaling.</summary>
    public static (int Width, int Height) OutputSize(int width, int height, int presetHeight)
    {
        var preset = Presets.FirstOrDefault(p => p.Height == presetHeight);
        var (outWidth, outHeight) = EncodingHelper.GetFixedOutputSize(
            width,
            height,
            null,
            null,
            preset.Width == 0 ? null : preset.Width,
            preset.Height == 0 ? null : preset.Height);
        return (outWidth ?? width, outHeight ?? height);
    }

    private static bool CanBurnIn(MediaStream stream) =>
        stream.IsTextSubtitleStream
        || MediaStream.IsPgsFormat(stream.Codec)
        || MediaStream.IsVobSubFormat(stream.Codec)
        || (stream.Codec ?? string.Empty).Contains("dvb", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Body of POST /JellyExport/Jobs. Only IDs, stream indices and validated values.</summary>
public sealed record ExportRequest
{
    public Guid ItemId { get; init; }

    public string? MediaSourceId { get; init; }

    public string? Name { get; init; }

    public int Height { get; init; }

    public int AudioIndex { get; init; } = -1;

    public AudioFormat AudioFormat { get; init; }

    public int SubtitleIndex { get; init; } = -1;

    public string? Encoder { get; init; }

    public int Quality { get; init; }

    /// <summary>Gets a value indicating whether to encode at the source's bit rate instead of at <see cref="Quality"/>.</summary>
    public bool OriginalBitrate { get; init; }
}
