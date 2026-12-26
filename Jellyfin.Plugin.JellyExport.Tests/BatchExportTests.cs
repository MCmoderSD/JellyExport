using Jellyfin.Plugin.JellyExport.Services;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class BatchExportTests
{
    private static readonly EncoderOption Av1 = new("av1_qsv", "AV1", 20, 40, 24);

    // German and Japanese audio, German full and forced subtitles
    private static readonly ExportOptions Complete = Episode(
        [new(1, "de", false, "German"), new(2, "ja", true, "Japanese")],
        [new(3, "de", "German", false), new(4, "de forced", "German", true)],
        defaultAudio: 1,
        defaultSubtitle: 3,
        heights: [0, 720]);

    // only German audio that cannot be copied, no forced subtitle, too small to scale down
    private static readonly ExportOptions Sparse = Episode(
        [new(5, "de", false, "German")],
        [new(6, "de", "German", false)],
        defaultAudio: 5,
        defaultSubtitle: -1,
        heights: [0]);

    private static readonly BatchRequest Request = new() { Encoder = "av1_qsv", Quality = 24, AudioFormat = AudioFormat.Copy };

    private static ExportOptions Episode(AudioOption[] audio, SubtitleOption[] subtitles, int defaultAudio, int defaultSubtitle, int[] heights) =>
        new(Guid.NewGuid(), "source", "name", defaultAudio, defaultSubtitle, false, audio, subtitles,
            heights.Select(h => new ResolutionOption(h, h.ToString())).ToList(), [Av1]);

    private static BatchOptions Options() => BatchOptions.Build(Guid.NewGuid(), [Complete, Sparse], 1);

    [Fact]
    public void OffersEveryLanguageWithTheNumberOfEpisodesThatHaveIt()
    {
        var options = Options();

        Assert.Equal((2, 1), (options.EpisodeCount, options.Skipped));
        Assert.Equal([("default", 2), ("German", 2), ("Japanese", 1)], options.Audio.Select(a => (a.Id, a.Episodes)));
        Assert.Equal(
            [("default", 2), ("none", 2), ("full:German", 2), ("forced:German", 1)],
            options.Subtitles.Select(s => (s.Id, s.Episodes)));
        Assert.Equal([0, 720], options.Resolutions.Select(r => r.Height));
    }

    [Fact]
    public void PicksTracksByLanguageInEachEpisode()
    {
        var batch = Request with { Audio = "Japanese", Subtitle = "forced:German", Height = 720 };

        var complete = BatchOptions.ForEpisode(Complete, batch, "a");
        var sparse = BatchOptions.ForEpisode(Sparse, batch, "b");

        Assert.Equal((2, 4, 720, AudioFormat.Copy), (complete.AudioIndex, complete.SubtitleIndex, complete.Height, complete.AudioFormat));
        // falls back to the default audio, burns nothing instead of the full subtitle, keeps the size, converts to AAC
        Assert.Equal((5, -1, 0, AudioFormat.Aac), (sparse.AudioIndex, sparse.SubtitleIndex, sparse.Height, sparse.AudioFormat));
    }

    [Fact]
    public void DefaultAndNoneFollowEachEpisode()
    {
        Assert.Equal(3, BatchOptions.ForEpisode(Complete, Request, "a").SubtitleIndex);
        Assert.Equal(-1, BatchOptions.ForEpisode(Sparse, Request, "a").SubtitleIndex);
        Assert.Equal(-1, BatchOptions.ForEpisode(Complete, Request with { Subtitle = "none" }, "a").SubtitleIndex);
    }

    [Fact]
    public void EpisodesWithoutAKnownBitrateUseCq()
    {
        var known = Complete with { VideoBitrate = 2_000_000 };
        var request = Request with { OriginalBitrate = true };

        Assert.Equal(1, BatchOptions.Build(Guid.NewGuid(), [known, Sparse], 0).WithBitrate);
        Assert.Null(BatchOptions.Build(Guid.NewGuid(), [known, Sparse], 0).Validate(request));
        Assert.NotNull(Options().Validate(request));
        Assert.True(BatchOptions.ForEpisode(known, request, "a").OriginalBitrate);
        Assert.False(BatchOptions.ForEpisode(Sparse, request, "b").OriginalBitrate);
        Assert.False(BatchOptions.ForEpisode(known, Request, "a").OriginalBitrate);
    }

    [Fact]
    public void RejectsEveryValueThatWasNotOffered()
    {
        var options = Options();

        Assert.Null(options.Validate(Request with { Audio = "Japanese", Subtitle = "forced:German" }));
        BatchRequest[] invalid =
        [
            Request with { Encoder = "libx264" },
            Request with { Quality = 41 },
            Request with { Height = 1080 },
            Request with { Audio = "French" },
            Request with { Subtitle = "forced:Japanese" },
            Request with { AudioFormat = (AudioFormat)7 }
        ];
        Assert.All(invalid, request => Assert.NotNull(options.Validate(request)));
    }
}
