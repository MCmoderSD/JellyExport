using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.JellyExport.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyExport.Services;

public enum JobState
{
    Queued,
    Running,
    Completed,
    Failed
}

public sealed class ExportJob
{
    public required Guid Id { get; init; }

    public required Guid UserId { get; init; }

    public required ExportRequest Request { get; init; }

    public required string FileName { get; init; }

    /// <summary>Gets the secret that authorizes the download of this one file.</summary>
    public required string Token { get; init; }

    /// <summary>Gets the position in which the job was asked for.</summary>
    public long Order { get; init; }

    /// <summary>Gets the "Export all" this job belongs to, or null for a single export.</summary>
    public Guid? BatchId { get; init; }

    public string? BatchName { get; init; }

    public JobState State { get; internal set; }

    public double Progress { get; internal set; }

    public long Size { get; internal set; }

    public string? Error { get; internal set; }

    public DateTime? Finished { get; internal set; }

    internal CancellationTokenSource Cancellation { get; } = new();

    internal Task Task { get; set; } = Task.CompletedTask;
}

/// <summary>An error whose message may be shown to the user.</summary>
public sealed class ExportException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Queue, ffmpeg processes and temporary files. Jobs live in memory only.</summary>
public sealed class ExportService(
    IApplicationPaths applicationPaths,
    IServerConfigurationManager serverConfiguration,
    ILibraryManager libraryManager,
    IUserManager userManager,
    IMediaSourceManager mediaSourceManager,
    IMediaEncoder mediaEncoder,
    ISubtitleEncoder subtitleEncoder,
    IAttachmentExtractor attachmentExtractor,
    IPathManager pathManager,
    ILocalizationManager localization,
    ILogger<ExportService> logger) : IHostedService, IDisposable
{
    private readonly ConcurrentDictionary<Guid, ExportJob> _jobs = new();
    private readonly ConcurrentDictionary<string, bool> _workingEncoders = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private long _sequence;

    private static PluginConfiguration Configuration => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    // Our own folder: Jellyfin empties its transcode folder on its own.
    private string Folder => Path.Combine(applicationPaths.CachePath, "jellyexport");

    public string OutputPath(ExportJob job) => Path.Combine(Folder, job.Id.ToString("N") + ".mp4");

    public Task StartAsync(CancellationToken cancellationToken)
    {
        DeleteOrphans(); // there are no jobs yet, so this removes everything left by the last run
        _ = SweepLoopAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        var jobs = _jobs.Values.ToList();
        foreach (var job in jobs)
        {
            await job.Cancellation.CancelAsync();
        }

        await Task.WhenAll(jobs.Select(j => j.Task)).WaitAsync(cancellationToken);
        _jobs.Clear();
        DeleteOrphans();
    }

    /// <summary>Gets the item if this user may see and download it. Call this on every request.</summary>
    public BaseItem CheckAccess(User user, Guid itemId)
    {
        var item = libraryManager.GetItemById<BaseItem>(itemId, user);
        if (item is not (Movie or Episode))
        {
            throw new ExportException(404, "Item not found.");
        }

        return item.CanDownload(user) ? item : throw new ExportException(403, "You are not allowed to download this item.");
    }

    public async Task<ExportOptions> GetOptionsAsync(User user, Guid itemId, string? mediaSourceId, CancellationToken cancellationToken)
    {
        var (item, source) = Resolve(user, itemId, mediaSourceId);
        var working = await TestEncodersAsync(false, cancellationToken);
        var name = item is Episode { IndexNumber: { } number } ? $"{number}. {item.Name}" : item.Name;
        return Options(item, name, source, working);
    }

    /// <summary>The episodes of a series or season this user can export, each with its own options.</summary>
    public async Task<(BatchOptions Options, IReadOnlyList<ExportOptions> Episodes, string Name)> GetBatchAsync(
        User user,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var item = libraryManager.GetItemById<BaseItem>(itemId, user);
        var fields = new DtoOptions(false);
        var (found, batchName) = item switch
        {
            Series series => (series.GetEpisodes(user, fields, false), series.Name),
            Season season => (season.GetEpisodes(user, fields, false), $"{season.SeriesName} - {season.Name}"),
            _ => throw new ExportException(404, "Item not found.")
        };

        var working = await TestEncodersAsync(false, cancellationToken);
        var episodes = new List<ExportOptions>();
        var skipped = 0;
        foreach (var episode in found.OfType<Episode>()
                     .Where(e => !e.IsVirtualItem)
                     .OrderBy(e => e.ParentIndexNumber)
                     .ThenBy(e => e.IndexNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var (_, source) = Resolve(user, episode.Id, null); // access is checked per episode
                episodes.Add(Options(episode, EpisodeName(episode, item is Series), source, working));
            }
            catch (ExportException)
            {
                skipped++;
            }
        }

        return episodes.Count > 0
            ? (BatchOptions.Build(item.Id, episodes, skipped), episodes, batchName)
            : throw new ExportException(400, "There is no episode you can export here.");
    }

    /// <summary>Queues an export. The request must already be validated against <see cref="ExportOptions"/>.</summary>
    public ExportJob Enqueue(Guid userId, ExportRequest request) => Add(userId, [request], null)[0];

    /// <summary>Queues all episodes of an "Export all". Together they count as one export towards the user's limit.</summary>
    public IReadOnlyList<ExportJob> EnqueueBatch(Guid userId, IReadOnlyList<ExportRequest> requests, string name) =>
        Add(userId, requests, name);

    public ExportJob? Find(Guid id) => _jobs.GetValueOrDefault(id);

    public IReadOnlyList<ExportJob> ForUser(Guid userId) =>
        _jobs.Values.Where(j => j.UserId == userId).OrderBy(j => j.Order).ToList();

    /// <summary>1 for the job that starts next, and so on, over all users.</summary>
    public IReadOnlyDictionary<Guid, int> QueuePositions() =>
        Queue().Select((job, index) => (job.Id, index)).ToDictionary(p => p.Id, p => p.index + 1);

    /// <summary>While true, queued jobs wait until exports are deleted or expire.</summary>
    public bool IsStorageFull() => LimitReached(StoredBytes(), Configuration.StorageLimitGb * 1024 * 1024 * 1024);

    /// <summary>A limit of 0 is switched off.</summary>
    public static bool LimitReached(double used, double limit) => limit > 0 && used >= limit;

    /// <summary>Removes the user's jobs of one "Export all"; finished files only if asked to.</summary>
    public bool RemoveBatch(Guid userId, Guid batchId, bool includeFinished)
    {
        lock (_gate)
        {
            var jobs = _jobs.Values
                .Where(j => j.UserId == userId && j.BatchId == batchId)
                .Where(j => includeFinished || j.State is JobState.Queued or JobState.Running)
                .ToList();
            foreach (var job in jobs)
            {
                Discard(job);
            }

            Schedule(); // only now, so none of the removed jobs gets started in between
            return jobs.Count > 0;
        }
    }

    /// <summary>Cancels and forgets one of the user's own jobs and deletes its file.</summary>
    public bool Remove(Guid userId, Guid id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) || job.UserId != userId)
            {
                return false;
            }

            Discard(job);
            Schedule();
            return true;
        }
    }

    // Must be called while holding _gate.
    private void Discard(ExportJob job)
    {
        _jobs.TryRemove(job.Id, out _);
        job.Cancellation.Cancel();
        TryDelete(OutputPath(job));
    }

    private IReadOnlyList<ExportJob> Add(Guid userId, IReadOnlyList<ExportRequest> requests, string? batchName)
    {
        lock (_gate)
        {
            var limit = Configuration.MaxJobsPerUser;
            var active = _jobs.Values
                .Where(j => j.UserId == userId && j.State is JobState.Queued or JobState.Running)
                .Select(j => j.BatchId ?? j.Id)
                .Distinct()
                .Count();
            if (LimitReached(active, limit))
            {
                throw new ExportException(409, $"You already have {limit} exports queued or running.");
            }

            if (IsStorageFull())
            {
                throw new ExportException(409, "The export storage is full. Delete finished exports or try again later.");
            }

            Guid? batchId = batchName is null ? null : Guid.NewGuid();
            var jobs = requests.Select(request => new ExportJob
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Request = request,
                FileName = ExportFileName.Sanitize(request.Name) + ".mp4",
                Token = RandomNumberGenerator.GetHexString(48),
                Order = ++_sequence,
                BatchId = batchId,
                BatchName = batchName
            }).ToList();
            foreach (var job in jobs)
            {
                _jobs[job.Id] = job;
            }

            Schedule();
            return jobs;
        }
    }

    // Single exports go before "Export all" jobs, so a whole series does not block everyone else.
    private IEnumerable<ExportJob> Queue() =>
        _jobs.Values.Where(j => j.State == JobState.Queued).OrderBy(j => j.BatchId is not null).ThenBy(j => j.Order);

    private ExportOptions Options(BaseItem item, string name, MediaSourceInfo source, IReadOnlyDictionary<VideoEncoder, bool> working) =>
        ExportOptions.Build(
            item.Id,
            ExportFileName.Sanitize(name),
            source,
            VideoEncoder.All.Where(e => working[e]),
            Configuration,
            code => string.IsNullOrEmpty(code) ? "Unknown" : localization.FindLanguageInfo(code)?.DisplayName ?? code);

    // Episode numbers repeat between seasons, so a whole series needs the season in the name.
    private static string EpisodeName(Episode episode, bool wholeSeries) => (episode.ParentIndexNumber, episode.IndexNumber) switch
    {
        ({ } season, { } number) when wholeSeries => FormattableString.Invariant($"S{season:00}E{number:00} - {episode.Name}"),
        (_, { } number) => FormattableString.Invariant($"{number}. {episode.Name}"),
        _ => episode.Name
    };

    public static bool TokenMatches(ExportJob job, string? token) =>
        token is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(job.Token), Encoding.UTF8.GetBytes(token));

    /// <summary>Runs a short test encode per encoder. Only successes are remembered.</summary>
    public async Task<IReadOnlyDictionary<VideoEncoder, bool>> TestEncodersAsync(bool retest, CancellationToken cancellationToken)
    {
        var device = DeviceArguments();
        var result = new Dictionary<VideoEncoder, bool>();
        foreach (var encoder in VideoEncoder.All)
        {
            var key = $"{mediaEncoder.EncoderPath}|{string.Join(' ', device)}|{encoder.Id}";
            var works = !retest && _workingEncoders.ContainsKey(key);
            if (!works)
            {
                List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", .. device];
                args.AddRange(["-f", "lavfi", "-i", "color=s=640x360:d=1", "-vf", "format=" + encoder.PixelFormat, "-c:v", encoder.Id, "-frames:v", "5", "-f", "null", "-"]);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    var (exitCode, _, errors) = await RunProcessAsync(mediaEncoder.EncoderPath, args, null, timeout.Token);
                    works = exitCode == 0;
                    if (!works)
                    {
                        logger.LogInformation("Encoder {Encoder} is not usable: {Errors}", encoder.Id, errors);
                    }
                }
                catch (Exception e) when (e is Win32Exception || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    logger.LogWarning(e, "Testing encoder {Encoder} failed", encoder.Id);
                }

                if (works)
                {
                    _workingEncoders[key] = true;
                }
                else
                {
                    _workingEncoders.TryRemove(key, out _);
                }
            }

            result[encoder] = works;
        }

        return result;
    }

    /// <summary>Reads a line of ffmpeg's -progress output as a percentage.</summary>
    public static double? ParseProgress(string line, long durationTicks)
    {
        const string Key = "out_time_us=";
        return durationTicks > 0
            && line.StartsWith(Key, StringComparison.Ordinal)
            && long.TryParse(line.AsSpan(Key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds)
                ? Math.Clamp(microseconds * 1000.0 / durationTicks, 0, 99.9)
                : null;
    }

    public void Dispose() => _stopping.Dispose();

    private (BaseItem Item, MediaSourceInfo Source) Resolve(User user, Guid itemId, string? mediaSourceId)
    {
        var item = CheckAccess(user, itemId);
        var sources = mediaSourceManager.GetStaticMediaSources(item, false, user);
        var source = (string.IsNullOrEmpty(mediaSourceId) ? sources.FirstOrDefault() : sources.FirstOrDefault(s => s.Id == mediaSourceId))
            ?? throw new ExportException(404, "Media source not found.");

        if (source.Protocol != MediaProtocol.File
            || source.VideoType != VideoType.VideoFile
            || source.IsInfiniteStream
            || source.VideoStream is null
            || !File.Exists(source.Path))
        {
            throw new ExportException(400, "This media cannot be exported. Only local video files are supported.");
        }

        return (item, source);
    }

    // Must be called while holding _gate.
    private void Schedule()
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        // shortcut: checked before each job starts, so a running one can overshoot. Check during encoding if disk space gets tight.
        if (IsStorageFull())
        {
            return;
        }

        var limit = Configuration.MaxConcurrentJobs;
        var free = limit > 0 ? limit - _jobs.Values.Count(j => j.State == JobState.Running) : int.MaxValue;
        foreach (var job in Queue().Take(Math.Max(0, free)).ToList())
        {
            job.State = JobState.Running;
            job.Task = Task.Run(() => RunJobAsync(job));
        }
    }

    private async Task RunJobAsync(ExportJob job)
    {
        var output = OutputPath(job);
        var state = JobState.Failed;
        try
        {
            var cancellationToken = job.Cancellation.Token;
            var (spec, duration) = await PrepareAsync(job, output, cancellationToken);
            Directory.CreateDirectory(Folder); // Jellyfin's cache cleanup removes empty folders
            var args = FfmpegArguments.Build(spec, DeviceArguments());
            logger.LogInformation("Exporting {File}: ffmpeg {Arguments}", job.FileName, string.Join(' ', args));

            var (exitCode, _, errors) = await RunProcessAsync(
                mediaEncoder.EncoderPath,
                args,
                line => job.Progress = ParseProgress(line, duration) ?? job.Progress,
                cancellationToken);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"ffmpeg exited with {exitCode}:\n{errors}");
            }

            job.Size = new FileInfo(output).Length;
            job.Progress = 100;
            state = JobState.Completed;
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            TryDelete(output);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Export {File} failed", job.FileName);
            job.Error = e is ExportException ? e.Message : "The export failed. See the server log for details.";
            TryDelete(output);
        }
        finally
        {
            lock (_gate)
            {
                job.Finished = DateTime.UtcNow;
                job.State = state;
                Schedule();
            }
        }
    }

    private async Task<(ExportSpec Spec, long DurationTicks)> PrepareAsync(ExportJob job, string output, CancellationToken cancellationToken)
    {
        var request = job.Request;
        var user = userManager.GetUserById(job.UserId) ?? throw new ExportException(403, "Unknown user.");
        var (_, source) = Resolve(user, request.ItemId, request.MediaSourceId); // rights may have changed while queued

        var streams = source.MediaStreams;
        var video = source.VideoStream;
        var (width, height) = ExportOptions.SourceSize(video);
        var size = ExportOptions.OutputSize(width, height, request.Height);
        var audio = streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == request.AudioIndex);
        if (audio is null && request.AudioIndex != -1)
        {
            throw new ExportException(400, "The selected audio track no longer exists.");
        }

        var subtitle = request.SubtitleIndex == -1
            ? null
            : streams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == request.SubtitleIndex)
                ?? throw new ExportException(400, "The selected subtitle track no longer exists.");

        var encoder = VideoEncoder.Find(request.Encoder) ?? throw new ExportException(400, "This codec is not available.");
        var keepHdr = ExportOptions.KeepsHdr(video, encoder);
        var toneMap = video.VideoRange == VideoRange.HDR && !keepHdr;
        if (toneMap && !mediaEncoder.SupportsFilter("tonemapx"))
        {
            throw new ExportException(400, "HDR sources need jellyfin-ffmpeg (tonemapx filter).");
        }

        int? bitrate = null;
        if (request.OriginalBitrate)
        {
            bitrate = ExportOptions.SourceBitrate(video) ?? throw new ExportException(400, "The bitrate of this video is no longer known.");
        }

        var spec = new ExportSpec
        {
            InputPath = source.Path,
            OutputPath = output,
            Encoder = encoder,
            Quality = request.Quality,
            Bitrate = bitrate,
            VideoIndex = EncodingHelper.FindIndex(streams, video),
            Size = size,
            Scale = size != (width, height),
            Deinterlace = video.IsInterlaced,
            ToneMap = toneMap,
            KeepHdr = keepHdr,
            ColorTransfer = video.ColorTransfer,
            FrameRate = video.ReferenceFrameRate, // r_frame_rate alone can be absurd (1000)
            AudioIndex = audio is null ? null : EncodingHelper.FindIndex(streams, audio),
            ExternalAudioPath = audio is { IsExternal: true } ? audio.Path : null,
            AudioFormat = request.AudioFormat,
            AudioChannels = audio?.Channels,
            Text = subtitle is { IsTextSubtitleStream: true } ? await PrepareTextAsync(subtitle, source, cancellationToken) : null,
            Graphical = subtitle is { IsTextSubtitleStream: false } ? await PrepareGraphicalAsync(subtitle, source, cancellationToken) : null
        };

        return (spec, source.RunTimeTicks ?? 0);
    }

    private async Task<TextSubtitle> PrepareTextAsync(MediaStream stream, MediaSourceInfo source, CancellationToken cancellationToken)
    {
        string path;
        string? charset = null;
        if (stream.IsExternal && !stream.Path.EndsWith(".mks", StringComparison.OrdinalIgnoreCase))
        {
            path = stream.Path;
            charset = await subtitleEncoder.GetSubtitleFileCharacterSet(stream, stream.Language ?? string.Empty, source, cancellationToken);
        }
        else
        {
            path = await subtitleEncoder.GetSubtitleFilePath(stream, source, cancellationToken);
        }

        // Fonts attached to the video file, used by ASS subtitles.
        if (source.MediaAttachments?.Count > 0)
        {
            await attachmentExtractor.ExtractAllAttachments(source.Path, source, cancellationToken);
        }

        var fonts = pathManager.GetAttachmentFolderPath(source.Id);
        return new TextSubtitle(path, charset, Directory.Exists(fonts) ? fonts : null);
    }

    private async Task<GraphicalSubtitle> PrepareGraphicalAsync(MediaStream stream, MediaSourceInfo source, CancellationToken cancellationToken)
    {
        var index = EncodingHelper.FindIndex(source.MediaStreams, stream);
        if (!stream.IsExternal)
        {
            return new GraphicalSubtitle(index, Width: stream.Width, Height: stream.Height);
        }

        var path = stream.Path;
        var idx = Path.ChangeExtension(path, ".idx"); // VobSub comes as a .sub/.idx pair
        if (path.EndsWith(".sub", StringComparison.OrdinalIgnoreCase) && File.Exists(idx))
        {
            path = idx;
        }

        var (_, output, _) = await RunProcessAsync(
            mediaEncoder.ProbePath,
            ["-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", "file:" + path],
            null,
            cancellationToken);
        double? start = double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
        return new GraphicalSubtitle(index, path, stream.Width, stream.Height, start);
    }

    private IReadOnlyList<string> DeviceArguments() =>
        FfmpegArguments.Device(serverConfiguration.GetEncodingOptions().QsvDevice, OperatingSystem.IsWindows(), File.Exists);

    // Arguments are passed one by one, never through a shell.
    private static async Task<(int ExitCode, string Output, string Errors)> RunProcessAsync(
        string fileName,
        IEnumerable<string> arguments,
        Action<string>? onOutput,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var output = new StringBuilder();
        var errors = new Queue<string>();
        var reading = Task.WhenAll(
            ReadLinesAsync(process.StandardOutput, onOutput ?? (line => output.AppendLine(line))),
            ReadLinesAsync(process.StandardError, line =>
            {
                errors.Enqueue(line);
                if (errors.Count > 30)
                {
                    errors.Dequeue();
                }
            }));
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            await reading;
        }

        return (process.ExitCode, output.ToString(), string.Join('\n', errors));
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            onLine(line);
        }
    }

    private async Task SweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    Sweep();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Cleaning up exports failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // server is stopping
        }
    }

    private void Sweep()
    {
        var hours = Configuration.RetentionHours;
        if (hours > 0)
        {
            var expired = DateTime.UtcNow - TimeSpan.FromHours(hours);
            foreach (var job in _jobs.Values.Where(j => j.Finished < expired))
            {
                _jobs.TryRemove(job.Id, out _);
            }
        }

        DeleteOrphans();
        lock (_gate)
        {
            Schedule(); // picks up a raised concurrency limit
        }
    }

    // Deletes export files no job refers to. A file locked by a running download is retried on the next sweep.
    private void DeleteOrphans()
    {
        try
        {
            if (!Directory.Exists(Folder))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(Folder, "*.mp4"))
            {
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) && !_jobs.ContainsKey(id))
                {
                    TryDelete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Could not clean up {Folder}", Folder); // must not stop the server from starting
        }
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(e, "Could not delete {File} yet", file);
        }
    }

    private long StoredBytes()
    {
        long total = 0;
        if (Directory.Exists(Folder))
        {
            foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("*.mp4"))
            {
                try
                {
                    total += file.Length;
                }
                catch (FileNotFoundException)
                {
                    // deleted while we were counting
                }
            }
        }

        return total;
    }
}
