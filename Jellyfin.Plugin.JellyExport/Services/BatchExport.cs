namespace Jellyfin.Plugin.JellyExport.Services;

/// <summary>A choice that works across episodes, where stream numbers differ.</summary>
public sealed record TrackChoice(string Id, string Label, int Episodes);

/// <summary>Body of POST /JellyExport/Batches.</summary>
public sealed record BatchRequest
{
    public Guid ItemId { get; init; }

    public int Height { get; init; }

    public string Audio { get; init; } = BatchOptions.Default;

    /// <summary>Gets the format; Copy means "where possible", other tracks become AAC.</summary>
    public AudioFormat AudioFormat { get; init; }

    public string Subtitle { get; init; } = BatchOptions.Default;

    public string? Encoder { get; init; }

    public int Quality { get; init; }

    /// <summary>Gets a value indicating whether to keep each source's bit rate; episodes without one use <see cref="Quality"/>.</summary>
    public bool OriginalBitrate { get; init; }
}

/// <summary>What the "Export all" dialog may offer for a series or season.</summary>
public sealed record BatchOptions(
    Guid ItemId,
    int EpisodeCount,
    int Skipped,
    IReadOnlyList<TrackChoice> Audio,
    IReadOnlyList<TrackChoice> Subtitles,
    IReadOnlyList<ResolutionOption> Resolutions,
    IReadOnlyList<EncoderOption> Encoders)
{
    /// <summary>Gets the number of episodes whose source bit rate is known.</summary>
    public int WithBitrate { get; init; }

    public const string Default = "default";
    public const string None = "none";

    public static BatchOptions Build(Guid itemId, IReadOnlyList<ExportOptions> episodes, int skipped)
    {
        var count = episodes.Count;
        var audio = new List<TrackChoice> { new(Default, "Default of each episode", count) };
        audio.AddRange(episodes
            .SelectMany(e => e.Audio.Select(a => a.Language).Distinct())
            .GroupBy(language => language)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new TrackChoice(g.Key, g.Key, g.Count())));

        var subtitles = new List<TrackChoice> { new(Default, "Default of each episode", count), new(None, "None", count) };
        subtitles.AddRange(episodes
            .SelectMany(e => e.Subtitles.Select(SubtitleId).Distinct())
            .GroupBy(id => id)
            .Select(g => new TrackChoice(g.Key, SubtitleLabel(g.Key), g.Count()))
            .OrderBy(choice => choice.Label, StringComparer.Ordinal));

        var heights = episodes.SelectMany(e => e.Resolutions.Select(r => r.Height)).Where(h => h > 0).Distinct().OrderDescending();
        List<ResolutionOption> resolutions = [new(0, "Original"), .. heights.Select(h => new ResolutionOption(h, $"{h}p"))];

        // An HDR episode's codec labels say what happens to HDR.
        var encoders = (episodes.FirstOrDefault(e => e.IsHdr) ?? episodes[0]).Encoders;

        return new BatchOptions(itemId, count, skipped, audio, subtitles, resolutions, encoders)
        {
            WithBitrate = episodes.Count(e => e.VideoBitrate is not null)
        };
    }

    /// <summary>Returns why the request is not allowed, or null if every value is one of the offered ones.</summary>
    public string? Validate(BatchRequest request)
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

        if (request.OriginalBitrate && WithBitrate == 0)
        {
            return "The bitrate of these videos is unknown. Choose CQ.";
        }

        if (Resolutions.All(r => r.Height != request.Height))
        {
            return "This resolution is not available.";
        }

        if (Audio.All(a => a.Id != request.Audio))
        {
            return "This audio language does not exist.";
        }

        if (!Enum.IsDefined(request.AudioFormat))
        {
            return "This audio format is not available.";
        }

        return Subtitles.All(s => s.Id != request.Subtitle) ? "This subtitle choice does not exist." : null;
    }

    /// <summary>
    /// Turns the choice into one episode's request. A missing audio language falls back to the episode's default track,
    /// a missing subtitle burns nothing in: full subtitles never replace forced ones.
    /// </summary>
    public static ExportRequest ForEpisode(ExportOptions episode, BatchRequest batch, string name)
    {
        var languages = episode.Audio.Where(a => a.Language == batch.Audio).ToList();
        var audio = languages.FirstOrDefault(a => a.Index == episode.DefaultAudioIndex)
            ?? languages.FirstOrDefault()
            ?? episode.Audio.FirstOrDefault(a => a.Index == episode.DefaultAudioIndex);

        var subtitle = batch.Subtitle switch
        {
            None => -1,
            Default => episode.DefaultSubtitleIndex,
            _ => episode.Subtitles.Where(s => SubtitleId(s) == batch.Subtitle)
                .OrderByDescending(s => s.Index == episode.DefaultSubtitleIndex)
                .Select(s => s.Index)
                .DefaultIfEmpty(-1)
                .First()
        };

        return new ExportRequest
        {
            ItemId = episode.ItemId,
            MediaSourceId = episode.MediaSourceId,
            Name = name,
            Height = episode.Resolutions.Any(r => r.Height == batch.Height) ? batch.Height : 0,
            AudioIndex = audio?.Index ?? -1,
            AudioFormat = batch.AudioFormat == AudioFormat.Copy && audio?.CanCopy != true ? AudioFormat.Aac : batch.AudioFormat,
            SubtitleIndex = subtitle,
            Encoder = batch.Encoder,
            Quality = batch.Quality,
            OriginalBitrate = batch.OriginalBitrate && episode.VideoBitrate is not null
        };
    }

    private static string SubtitleId(SubtitleOption subtitle) => (subtitle.Forced ? "forced:" : "full:") + subtitle.Language;

    private static string SubtitleLabel(string id)
    {
        var parts = id.Split(':', 2);
        return parts[0] == "forced" ? parts[1] + " - Forced" : parts[1];
    }
}
