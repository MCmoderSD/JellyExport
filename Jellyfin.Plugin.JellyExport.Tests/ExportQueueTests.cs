using System.Collections.Concurrent;
using Jellyfin.Plugin.JellyExport.Configuration;
using Jellyfin.Plugin.JellyExport.Services;

namespace Jellyfin.Plugin.JellyExport.Tests;

public class ExportQueueTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly PluginConfiguration _configuration = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<JobState>> _running = new();
    private readonly ConcurrentBag<Guid> _deleted = [];
    private readonly ExportQueue _queue;
    private bool _full;

    public ExportQueueTests() =>
        _queue = new ExportQueue(() => _configuration, () => _full, job => Running(job).Task, job => _deleted.Add(job.Id));

    private TaskCompletionSource<JobState> Running(ExportJob job) => _running.GetOrAdd(job.Id, _ => new());

    private ExportJob Add(Guid user) => _queue.Add(user, [new ExportRequest { Name = "x" }])[0];

    private IReadOnlyList<ExportJob> AddBatch(Guid user) =>
        _queue.Add(user, [new ExportRequest { Name = "1" }, new ExportRequest { Name = "2" }], "Series");

    [Fact]
    public void NobodyCanSeeOrRemoveAnotherUsersJobs()
    {
        var single = Add(Alice);
        var batch = AddBatch(Alice);

        Assert.Empty(_queue.ForUser(Bob));
        Assert.False(_queue.Remove(Bob, single.Id));
        Assert.False(_queue.RemoveBatch(Bob, batch[0].BatchId!.Value, true));
        Assert.Equal(3, _queue.ForUser(Alice).Count);
        Assert.Empty(_deleted);

        Assert.True(_queue.Remove(Alice, single.Id));
        Assert.Equal([single.Id], _deleted);
    }

    [Fact]
    public async Task RunsAsManyAsAllowedAndSingleExportsFirst()
    {
        var first = Add(Alice);
        var batch = AddBatch(Alice);
        var single = Add(Bob);
        Assert.Equal(JobState.Running, first.State);
        Assert.Equal(JobState.Queued, single.State);
        Assert.Equal((1, 2), (_queue.Positions()[single.Id], _queue.Positions()[batch[0].Id]));

        Running(first).SetResult(JobState.Completed);
        await first.Task;

        Assert.Equal(JobState.Completed, first.State);
        Assert.Equal(JobState.Running, single.State);
        Assert.Equal(JobState.Queued, batch[0].State);
    }

    [Fact]
    public void AnExportAllCountsAsOneTowardsTheUsersLimit()
    {
        _configuration.MaxJobsPerUser = 2;
        AddBatch(Alice);
        Add(Alice);

        Assert.Equal(409, Assert.Throws<ExportException>(() => Add(Alice)).StatusCode);
        Add(Bob);
    }

    [Fact]
    public void NothingStartsWhileTheStorageIsFull()
    {
        _configuration.MaxConcurrentJobs = 1;
        var first = Add(Alice);
        var waiting = Add(Alice);
        _full = true;

        Assert.Throws<ExportException>(() => Add(Alice));
        _queue.Remove(Alice, first.Id); // would free the slot
        Assert.Equal(JobState.Queued, waiting.State);
    }

    [Fact]
    public void RemoveAllDeletesEveryonesJobs()
    {
        Add(Alice);
        AddBatch(Bob);

        _queue.RemoveAll();

        Assert.Empty(_queue.ForUser(Alice));
        Assert.Empty(_queue.ForUser(Bob));
        Assert.Equal(3, _deleted.Count);
    }

    [Fact]
    public async Task ForgetsJobsThatFinishedBeforeTheCutoff()
    {
        var job = Add(Alice);
        Running(job).SetResult(JobState.Completed);
        await job.Task;

        _queue.Expire(DateTime.UtcNow.AddHours(-1));
        Assert.NotNull(_queue.Find(job.Id));
        _queue.Expire(DateTime.UtcNow.AddHours(1));
        Assert.Null(_queue.Find(job.Id));
    }
}
