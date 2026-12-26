using Jellyfin.Plugin.JellyExport.Configuration;
using Jellyfin.Plugin.JellyExport.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class ExportOptionsTests
{
    private static MediaSourceInfo Source(int width = 1920, int height = 1080) => new()
    {
        Id = "source",
        DefaultAudioStreamIndex = 2,
        DefaultSubtitleStreamIndex = 4,
        MediaStreams =
        [
            new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", Width = width, Height = height },
            new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac" },
            new MediaStream { Index = 2, Type = MediaStreamType.Audio, Codec = "dts" },
            new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Codec = "subrip" },
            new MediaStream { Index = 4, Type = MediaStreamType.Subtitle, Codec = "PGSSUB" }
        ]
    };

    private static ExportOptions Options(PluginConfiguration? configuration = null, MediaSourceInfo? source = null) =>
        ExportOptions.Build(Guid.NewGuid(), "Name", source ?? Source(), VideoEncoder.All, configuration ?? new PluginConfiguration());

    private static readonly ExportRequest Valid = new() { Encoder = "av1_qsv", Quality = 24, AudioIndex = 1, SubtitleIndex = 4 };

    [Fact]
    public void OffersTracksAndPreselectsTheDefaults()
    {
        var options = Options();

        Assert.Equal([1, 2], options.Audio.Select(a => a.Index));
        Assert.Equal([true, false], options.Audio.Select(a => a.CanCopy));
        Assert.Equal([3, 4], options.Subtitles.Select(s => s.Index));
        Assert.Equal(2, options.DefaultAudioIndex);
        Assert.Equal(4, options.DefaultSubtitleIndex);
        Assert.False(options.IsHdr);
    }

    [Theory]
    [InlineData(1920, 1080, new[] { 0, 720, 480 })]
    [InlineData(3840, 2160, new[] { 0, 1080, 720, 480 })]
    [InlineData(720, 480, new[] { 0 })]
    public void NeverUpscales(int width, int height, int[] offered) =>
        Assert.Equal(offered, Options(source: Source(width, height)).Resolutions.Select(r => r.Height));

    [Fact]
    public void CroppedPictureFitsThePresetBox() =>
        Assert.Equal((1280, 532), ExportOptions.OutputSize(1920, 800, 720));

    [Fact]
    public void DisabledEncodersAreNotOfferedAndLimitsStayInsideIcqRange()
    {
        var configuration = new PluginConfiguration
        {
            Av1 = new EncoderSettings { Enabled = false },
            Hevc = new EncoderSettings { MinQuality = 0, MaxQuality = 99, DefaultQuality = 70 }
        };

        var options = Options(configuration);

        Assert.Equal(["hevc_qsv", "h264_qsv"], options.Encoders.Select(e => e.Id));
        Assert.Equal(new EncoderOption("hevc_qsv", "HEVC (H.265)", 1, 51, 51), options.Encoders[0]);
    }

    [Theory]
    [InlineData("smpte2084", null, true)]
    [InlineData("arib-std-b67", null, true)]
    [InlineData("smpte2084", 5, false)]
    public void HdrStaysWithTenBitCodecsUnlessThereIsNoBaseLayer(string transfer, int? dolbyVisionProfile, bool kept)
    {
        var video = new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", ColorTransfer = transfer };
        if (dolbyVisionProfile is { } profile)
        {
            (video.DvProfile, video.RpuPresentFlag, video.BlPresentFlag, video.DvBlSignalCompatibilityId) = (profile, 1, 1, 0);
        }

        Assert.Equal(kept, ExportOptions.KeepsHdr(video, VideoEncoder.Av1));
        Assert.Equal(kept, ExportOptions.KeepsHdr(video, VideoEncoder.Hevc));
        Assert.False(ExportOptions.KeepsHdr(video, VideoEncoder.H264));
    }

    [Fact]
    public void CodecsSayWhatHappensToHdr()
    {
        var source = Source();
        source.MediaStreams[0].ColorTransfer = "smpte2084";

        Assert.Equal(
            ["AV1 - HDR", "HEVC (H.265) - HDR", "AVC (H.264) - converted to SDR"],
            Options(source: source).Encoders.Select(e => e.Label));
    }

    [Fact]
    public void AcceptsAnOfferedRequest() => Assert.Null(Options().Validate(Valid));

    [Theory]
    [InlineData(1812655, 1812655)]
    [InlineData(0, null)]
    [InlineData(null, null)]
    public void TheOriginalBitrateNeedsAKnownSourceBitrate(int? source, int? offered)
    {
        var media = Source();
        media.MediaStreams[0].BitRate = source;

        var options = Options(source: media);

        Assert.Equal(offered, options.VideoBitrate);
        Assert.Equal(offered is null, options.Validate(Valid with { OriginalBitrate = true }) is not null);
    }

    [Fact]
    public void RejectsEveryValueThatWasNotOffered()
    {
        var options = Options();
        ExportRequest[] invalid =
        [
            Valid with { Encoder = "libx264" },
            Valid with { Quality = 19 },
            Valid with { Quality = 41 },
            Valid with { Height = 1080 },
            Valid with { AudioIndex = 0 },
            Valid with { AudioIndex = -1 },
            Valid with { AudioIndex = 2, AudioFormat = AudioFormat.Copy },
            Valid with { AudioFormat = (AudioFormat)7 },
            Valid with { SubtitleIndex = 1 }
        ];

        Assert.All(invalid, request => Assert.NotNull(options.Validate(request)));
    }
}
