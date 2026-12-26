using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jellyfin.Plugin.JellyExport.Configuration;

namespace Jellyfin.Plugin.JellyExport.Services;

/// <summary>
/// Who may see and remove which job, and what runs next. Encoding and files are passed in, so this can be tested.
/// </summary>
public sealed class ExportQueue(
    Func<PluginConfiguration> configuration,
    Func<bool> storageFull,
    Func<ExportJob, Task<JobState>> run,
    Action<ExportJob> deleteFile)
{
    private readonly ConcurrentDictionary<Guid, ExportJob> _jobs = new();
    private readonly Lock _gate = new();
    private long _sequence;
    private bool _stopped;

    /// <summary>
    /// Queues exports; a request must already be validated against <see cref="ExportOptions"/>.
    /// All of one "Export all" (with a name) count as one export towards the user's limit.
    /// </summary>
    public IReadOnlyList<ExportJob> Add(Guid userId, IReadOnlyList<ExportRequest> requests, string? batchName = null)
    {
        lock (_gate)
        {
            var limit = configuration().MaxJobsPerUser;
            var active = _jobs.Values
                .Where(j => j.UserId == userId && j.State is JobState.Queued or JobState.Running)
                .Select(j => j.BatchId ?? j.Id)
                .Distinct()
                .Count();
            if (ExportService.LimitReached(active, limit))
            {
                throw new ExportException(409, $"You already have {limit} exports queued or running.");
            }

            if (storageFull())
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

    public ExportJob? Find(Guid id) => _jobs.GetValueOrDefault(id);

    public IReadOnlyList<ExportJob> ForUser(Guid userId) =>
        _jobs.Values.Where(j => j.UserId == userId).OrderBy(j => j.Order).ToList();

    /// <summary>1 for the job that starts next, and so on, over all users.</summary>
    public IReadOnlyDictionary<Guid, int> Positions() =>
        Waiting().Select((job, index) => (job.Id, index)).ToDictionary(p => p.Id, p => p.index + 1);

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

    /// <summary>For admins: cancels and deletes the jobs of all users.</summary>
    public void RemoveAll()
    {
        lock (_gate)
        {
            foreach (var job in _jobs.Values.ToList())
            {
                Discard(job);
            }
        }
    }

    /// <summary>Forgets jobs that finished before the given time. Their files are then orphans.</summary>
    public void Expire(DateTime before)
    {
        foreach (var job in _jobs.Values.Where(j => j.Finished < before))
        {
            _jobs.TryRemove(job.Id, out _);
        }
    }

    /// <summary>Starts waiting jobs if there is room for them.</summary>
    public void Schedule()
    {
        lock (_gate)
        {
            // shortcut: checked before each job starts, so a running one can overshoot. Check during encoding if disk space gets tight.
            if (_stopped || storageFull())
            {
                return;
            }

            var limit = configuration().MaxConcurrentJobs;
            var free = limit > 0 ? limit - _jobs.Values.Count(j => j.State == JobState.Running) : int.MaxValue;
            foreach (var job in Waiting().Take(Math.Max(0, free)).ToList())
            {
                job.State = JobState.Running;
                job.Task = Task.Run(() => RunAsync(job));
            }
        }
    }

    /// <summary>Cancels all jobs, waits for the running ones and forgets everything.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        List<ExportJob> jobs;
        lock (_gate)
        {
            _stopped = true;
            jobs = _jobs.Values.ToList();
        }

        foreach (var job in jobs)
        {
            await job.Cancellation.CancelAsync();
        }

        await Task.WhenAll(jobs.Select(j => j.Task)).WaitAsync(cancellationToken);
        _jobs.Clear();
    }

    // Single exports go before "Export all" jobs, so a whole series does not block everyone else.
    private IEnumerable<ExportJob> Waiting() =>
        _jobs.Values.Where(j => j.State == JobState.Queued).OrderBy(j => j.BatchId is not null).ThenBy(j => j.Order);

    // Must be called while holding _gate.
    private void Discard(ExportJob job)
    {
        _jobs.TryRemove(job.Id, out _);
        job.Cancellation.Cancel();
        deleteFile(job);
    }

    private async Task RunAsync(ExportJob job)
    {
        var state = JobState.Failed;
        try
        {
            state = await run(job);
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
}
