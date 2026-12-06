// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>The jobs: one per item, two in all, kept an hour after they end, cancelled on request.</summary>
public sealed class JobStoreTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly FakeClock _clock = new();
    private readonly JobStore _store;

    public JobStoreTests() => _store = new JobStore(_clock, NullLogger<JobStore>.Instance);

    /// <summary>Work that runs until told how it ends, or until cancelled.</summary>
    private sealed class Held
    {
        private readonly TaskCompletionSource<JobEnd> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EditJob? Job { get; private set; }

        public async Task<JobEnd> Work(EditJob job, CancellationToken token)
        {
            Job = job;
            Started.TrySetResult(true);
            using (token.Register(() => _end.TrySetCanceled(token)))
            {
                return await _end.Task.ConfigureAwait(false);
            }
        }

        public void End(JobEnd end) => _end.TrySetResult(end);

        public void Throw() => _end.TrySetException(new IOException("disk full"));
    }

    private EditJob Start(Guid item, Held held, string fileName = "Video.spa.Fixed.mka") =>
        _store.TryStart(item, fileName, held.Work) ?? throw new InvalidOperationException("busy");

    private static async Task Ended(EditJob job) => await job.Completion.WaitAsync(Wait);

    [Fact]
    public async Task OneJobAtATimePerItem()
    {
        var item = Guid.NewGuid();
        var first = new Held();
        var job = Start(item, first);
        await first.Started.Task.WaitAsync(Wait);
        Assert.True(_store.IsBusy(item));
        Assert.Null(_store.TryStart(item, "other.mka", new Held().Work));
        first.End(JobEnd.Done);
        await Ended(job);
        Assert.False(_store.IsBusy(item));
        Assert.NotNull(_store.TryStart(item, "other.mka", new Held().Work));
    }

    [Fact]
    public async Task TwoJobsAtATimeInAll()
    {
        var first = new Held();
        var job = Start(Guid.NewGuid(), first);
        Start(Guid.NewGuid(), new Held());
        var third = Guid.NewGuid();
        Assert.True(_store.IsBusy(third));
        Assert.Null(_store.TryStart(third, "x.mka", new Held().Work));
        first.End(JobEnd.Failed);
        await Ended(job);
        Assert.NotNull(_store.TryStart(third, "x.mka", new Held().Work));
    }

    [Fact]
    public async Task ARunningJobSaysSoWithItsProgress()
    {
        var held = new Held();
        var item = Guid.NewGuid();
        var job = Start(item, held);
        await held.Started.Task.WaitAsync(Wait);
        held.Job!.Report(0.4217);
        var status = _store.Find(job.Id)!;
        Assert.Equal(new JobStatus(job.Id.ToString("N"), item.ToString("N"), "running", 0.422, null, "Video.spa.Fixed.mka"), status);
        Assert.Matches("^[0-9a-f]{32}$", status.JobId);
        held.Job.Report(1);
        Assert.Equal(0.99, _store.Find(job.Id)!.Progress);
    }

    [Fact]
    public async Task ADoneJobIsAtOne()
    {
        var held = new Held();
        var job = Start(Guid.NewGuid(), held);
        held.End(JobEnd.Done);
        await Ended(job);
        var status = _store.Find(job.Id)!;
        Assert.Equal(("done", 1.0, (string?)null), (status.State, status.Progress, status.Error));
    }

    [Theory]
    [InlineData("ffmpeg-failed")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    public async Task AFailedJobSaysWhy(string error)
    {
        var held = new Held();
        var job = Start(Guid.NewGuid(), held);
        held.End(new JobEnd(error));
        await Ended(job);
        var status = _store.Find(job.Id)!;
        Assert.Equal(("failed", error), (status.State, status.Error));
    }

    [Fact]
    public async Task WorkThatThrowsFailedWithFfmpegFailed()
    {
        var held = new Held();
        var job = Start(Guid.NewGuid(), held);
        held.Throw();
        await Ended(job);
        Assert.Equal(("failed", "ffmpeg-failed"), (_store.Find(job.Id)!.State, _store.Find(job.Id)!.Error));
    }

    [Fact]
    public async Task CancellingStopsTheWorkAndWaitsForIt()
    {
        var held = new Held();
        var item = Guid.NewGuid();
        var job = Start(item, held);
        await held.Started.Task.WaitAsync(Wait);
        Assert.True(await _store.CancelAsync(job.Id));
        Assert.True(job.Completion.IsCompleted);
        Assert.Equal(("failed", "cancelled"), (_store.Find(job.Id)!.State, _store.Find(job.Id)!.Error));
        Assert.False(_store.IsBusy(item));
    }

    [Fact]
    public async Task CancellingAnEndedJobLeavesItAsItEnded()
    {
        var held = new Held();
        var job = Start(Guid.NewGuid(), held);
        held.End(JobEnd.Done);
        await Ended(job);
        Assert.True(await _store.CancelAsync(job.Id));
        Assert.Equal("done", _store.Find(job.Id)!.State);
    }

    [Fact]
    public async Task AnUnknownJobIsNotFound()
    {
        Assert.Null(_store.Find(Guid.NewGuid()));
        Assert.False(await _store.CancelAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task EndedJobsAreKeptForAnHour()
    {
        var held = new Held();
        var job = Start(Guid.NewGuid(), held);
        held.End(JobEnd.Done);
        await Ended(job);
        _clock.Advance(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59));
        Assert.NotNull(_store.Find(job.Id));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(_store.Find(job.Id));
    }

    [Fact]
    public async Task RunningJobsAreNeverForgotten()
    {
        var held = new Held();
        var job = Start(Guid.NewGuid(), held);
        await held.Started.Task.WaitAsync(Wait);
        _clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal("running", _store.Find(job.Id)!.State);
        held.End(JobEnd.Done);
        await Ended(job);
    }

    [Fact]
    public async Task StoppingTheServerCancelsEveryRunningJob()
    {
        var first = new Held();
        var second = new Held();
        var one = Start(Guid.NewGuid(), first);
        var two = Start(Guid.NewGuid(), second);
        await Task.WhenAll(first.Started.Task, second.Started.Task).WaitAsync(Wait);
        await _store.CancelAllAsync();
        Assert.Equal("cancelled", _store.Find(one.Id)!.Error);
        Assert.Equal("cancelled", _store.Find(two.Id)!.Error);
    }

    [Fact]
    public void TheLimitsAreTheContracts()
    {
        Assert.Equal(2, JobStore.MaxRunning);
        Assert.Equal(TimeSpan.FromHours(1), JobStore.KeepFor);
    }
}
