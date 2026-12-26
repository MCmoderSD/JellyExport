using Jellyfin.Plugin.JellyExport.Services;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class FfmpegArgumentsTests
{
    private static readonly ExportSpec Spec = new()
    {
        InputPath = "/media/Episode: 1.mkv",
        OutputPath = "/cache/out.mp4",
        Encoder = VideoEncoder.Av1,
        Quality = 24,
        VideoIndex = 0,
        Size = (1920, 1080),
        AudioIndex = 1,
        AudioChannels = 2
    };

    private static string Build(ExportSpec spec) => string.Join(' ', FfmpegArguments.Build(spec, []));

    private static string Filter(ExportSpec spec)
    {
        var args = FfmpegArguments.Build(spec, []).ToList();
        return args[args.IndexOf("-filter_complex") + 1];
    }

    [Theory]
    [InlineData("/dev/dri/renderD129", true, "vaapi=va:/dev/dri/renderD129,driver=iHD")]
    [InlineData("/dev/dri/renderD129", false, "vaapi=va:,vendor_id=0x8086,driver=iHD")]
    [InlineData("", false, "vaapi=va:,vendor_id=0x8086,driver=iHD")]
    public void LinuxDerivesQsvFromVaapi(string device, bool exists, string vaapi) =>
        Assert.Equal(
            ["-init_hw_device", vaapi, "-init_hw_device", "qsv=qs@va", "-filter_hw_device", "qs"],
            FfmpegArguments.Device(device, false, _ => exists));

    [Theory]
    [InlineData("", "d3d11va=dx11:,vendor=0x8086")]
    [InlineData("1", "d3d11va=dx11:1")]
    public void WindowsDerivesQsvFromD3d11(string device, string d3d) =>
        Assert.Equal(d3d, FfmpegArguments.Device(device, true, _ => false)[1]);

    [Fact]
    public void WithoutSubtitleTheWholeCommandIsMinimal() =>
        Assert.Equal(
            "-hide_banner -nostdin -y -loglevel warning -nostats -progress pipe:1 -i file:/media/Episode: 1.mkv"
            + " -filter_complex [0:0]format=yuv420p10,format=p010le[v] -map [v] -map 0:1"
            + " -c:v av1_qsv -preset veryslow -bf 7 -global_quality 24 -c:a aac -b:a 320k -movflags +faststart /cache/out.mp4",
            Build(Spec));

    [Fact]
    public void TheOriginalBitrateReplacesCq()
    {
        var command = Build(Spec with { Bitrate = 1812655 });

        Assert.Contains("-preset veryslow -bf 7 -b:v 1812655 -maxrate 3625310 -bufsize 7250620 -c:a", command);
        Assert.DoesNotContain("-global_quality", command);
    }

    [Fact]
    public void ExternalPgsKeepsItsOwnTimestamps()
    {
        var spec = Spec with { Graphical = new GraphicalSubtitle(0, "/media/a.sup", 1920, 1080, 181.5) };

        Assert.Contains("-itsoffset 181.5 -canvas_size 1920x1080 -i file:/media/a.sup", Build(spec));
        Assert.Equal(
            "[0:0]format=yuv420p10[m];[1:0]scale,scale=1920:1080:lanczos[s];"
            + "[m][s]overlay=eof_action=pass:repeatlast=0:format=yuv420p10,format=p010le[v]",
            Filter(spec));
    }

    [Fact]
    public void EmbeddedPgsSetsTheCanvasOfTheVideoInput()
    {
        var spec = Spec with { Size = (1920, 800), Graphical = new GraphicalSubtitle(2, null, 1920, 1080) };

        Assert.Contains("-canvas_size 1920x1080 -i file:/media/Episode: 1.mkv", Build(spec));
        Assert.DoesNotContain("-itsoffset", Build(spec));
        Assert.Contains("[0:2]scale,scale=-1:800:lanczos,crop,pad=", Filter(spec));
    }

    [Fact]
    public void TextSubtitlePathsSurviveBothEscapingLevels()
    {
        var spec = Spec with { Text = new TextSubtitle(@"C:\it's.srt", "windows-1252", "/fonts") };

        Assert.Equal(
            @"[0:0]format=yuv420p10,subtitles=f='C\:/it'\\\''s.srt':charenc=windows-1252:fontsdir='/fonts',format=p010le[v]",
            Filter(spec));
    }

    [Fact]
    public void ExternalAudioAndSubtitleGetTheirOwnInputs()
    {
        var spec = Spec with
        {
            AudioIndex = 0,
            ExternalAudioPath = "/media/a.mka",
            Graphical = new GraphicalSubtitle(0, "/media/a.sup")
        };

        Assert.Contains("-i file:/media/a.sup -i file:/media/a.mka", Build(spec));
        Assert.Contains("-map 2:0", Build(spec));
    }

    [Fact]
    public void HdrIsToneMappedAfterScaling()
    {
        var spec = Spec with { ToneMap = true, ColorTransfer = "arib-std-b67", Scale = true, Size = (1280, 720), Deinterlace = true };

        Assert.StartsWith(
            "[0:0]setparams=color_primaries=bt2020:color_trc=arib-std-b67:colorspace=bt2020nc,bwdif=mode=send_frame,scale=1280:720:flags=lanczos,tonemapx=",
            Filter(spec));
    }

    [Fact]
    public void H264IsEightBit()
    {
        var spec = Spec with { Encoder = VideoEncoder.H264, Graphical = new GraphicalSubtitle(2) };

        Assert.StartsWith("[0:0]format=yuv420p[m];", Filter(spec));
        Assert.EndsWith("format=yuv420,format=nv12[v]", Filter(spec));
    }

    [Fact]
    public void HevcIsTaggedAndAudioCanBeCopied()
    {
        var command = Build(Spec with { Encoder = VideoEncoder.Hevc, AudioFormat = AudioFormat.Copy });

        Assert.Contains("-tag:v hvc1", command);
        Assert.Contains("-c:a copy", command);
        Assert.DoesNotContain("-b:a", command);
    }

    [Fact]
    public void WithoutAudioNoAudioIsMapped()
    {
        var command = Build(Spec with { AudioIndex = null });

        Assert.DoesNotContain("-map 0:", command);
        Assert.DoesNotContain("-c:a", command);
    }

    [Theory]
    [InlineData(AudioFormat.Aac, 1, "-c:a aac -b:a 160k -movflags")]
    [InlineData(AudioFormat.Aac, 6, "-c:a aac -b:a 768k -ac 6 -movflags")]
    [InlineData(AudioFormat.Aac, 8, "-c:a aac -b:a 768k -ac 6 -movflags")]
    [InlineData(AudioFormat.Ac3, 2, "-c:a ac3 -b:a 640k -movflags")]
    [InlineData(AudioFormat.Ac3, 8, "-c:a ac3 -b:a 640k -ac 6 -movflags")]
    public void ReencodedAudioKeepsUpTo51AtHighBitrate(AudioFormat format, int channels, string expected) =>
        Assert.Contains(expected, Build(Spec with { AudioFormat = format, AudioChannels = channels }));

    [Fact]
    public void KeptHdrIsNotToneMapped() =>
        Assert.Equal(
            "[0:0]setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc,format=yuv420p10,format=p010le[v]",
            Filter(Spec with { KeepHdr = true, ColorTransfer = "smpte2084" }));

    [Fact]
    public void TextSubtitlesAreDimmedInHdr()
    {
        var filter = Filter(Spec with { KeepHdr = true, FrameRate = 23.976f, Text = new TextSubtitle("/s.ass") });

        Assert.DoesNotContain("format=yuv420p10,subtitles", filter);
        Assert.Contains(
            "[m];color=c=black@0.0:s=1920x1080:r=23.976,format=rgba,subtitles=f='/s.ass':alpha=1,unpremultiply=inplace=1,"
            + "lutrgb=r=val*0.58:g=val*0.58:b=val*0.58,scale=out_color_matrix=bt2020nc:out_range=tv,format=yuva420p10le[s];"
            + "[m][s]overlay=shortest=1:format=yuv420p10,format=p010le[v]",
            filter);
    }

    [Theory]
    [InlineData("smpte2084", 148)]
    [InlineData("arib-std-b67", 191)]
    public void BitmapSubtitlesAreCappedInHdr(string transfer, int cap)
    {
        var filter = Filter(Spec with { KeepHdr = true, ColorTransfer = transfer, Graphical = new GraphicalSubtitle(2) });

        Assert.Contains($",format=rgba,lutrgb=r='min(val,{cap})':g='min(val,{cap})':b='min(val,{cap})',", filter);
        Assert.Contains($"color_trc={transfer}", filter);
    }

    [Theory]
    [InlineData("out_time_us=30000000", 50.0)]
    [InlineData("out_time_us=90000000", 99.9)]
    [InlineData("out_time_us=N/A", null)]
    [InlineData("frame=12", null)]
    public void ProgressIsReadFromFfmpeg(string line, double? percent) =>
        Assert.Equal(percent, ExportService.ParseProgress(line, TimeSpan.FromMinutes(1).Ticks));
}
