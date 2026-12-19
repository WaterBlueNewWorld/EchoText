// EchoText — audio tracks beside the video for Jellyfin

using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText.Jobs;

/// <summary>The errors a job can end with (<see cref="JobStatus.Error"/>).</summary>
public static class JobErrors
{
    /// <summary>FFmpeg failed, or its result couldn't be put in place (the server's log says which).</summary>
    public const string FfmpegFailed = "ffmpeg-failed";

    /// <summary>FFmpeg took longer than 30 minutes and was stopped.</summary>
    public const string Timeout = "timeout";

    /// <summary>It was cancelled (<c>DELETE /EchoText/Jobs/{jobId}</c>, or the server stopping).</summary>
    public const string Cancelled = "cancelled";
}

/// <summary>How a job's work ended: done (no error), or one of <see cref="JobErrors"/>.</summary>
/// <param name="Error">Why it failed; null when it is done.</param>
public sealed record JobEnd(string? Error)
{
    /// <summary>Gets the end of a job that made its file.</summary>
    public static JobEnd Done { get; } = new((string?)null);

    /// <summary>Gets the end of a job FFmpeg failed.</summary>
    public static JobEnd Failed { get; } = new(JobErrors.FfmpegFailed);

    /// <summary>Gets the end of a job that took too long.</summary>
    public static JobEnd TimedOut { get; } = new(JobErrors.Timeout);

    /// <summary>Gets the end of a cancelled job.</summary>
    public static JobEnd Cancelled { get; } = new(JobErrors.Cancelled);
}

/// <summary>A job as <c>GET /EchoText/Jobs/{jobId}</c> answers it.</summary>
/// <param name="JobId">The job (32 hex digits).</param>
/// <param name="ItemId">The item whose track it edits (32 hex digits, as Jellyfin writes ids).</param>
/// <param name="State"><c>running</c>, <c>done</c> or <c>failed</c>.</param>
/// <param name="Progress">How much is done, from 0 to 1 (0 while unknown; 1 once done).</param>
/// <param name="Error">Why it failed (<see cref="JobErrors"/>); left out while running or done.</param>
/// <param name="FileName">The name of the file it writes (no folder).</param>
public sealed record JobStatus(
    string JobId,
    string ItemId,
    string State,
    double Progress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    string FileName);

/// <summary>One edit, running in the background (<see cref="JobStore"/>).</summary>
public sealed class EditJob : IDisposable
{
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cancellation = new();
    private double _progress;
    private JobEnd? _end;

    internal EditJob(Guid id, Guid itemId, string fileName)
    {
        Id = id;
        ItemId = itemId;
        FileName = fileName;
    }

    /// <summary>Gets the job's id.</summary>
    public Guid Id { get; }

    /// <summary>Gets the item whose track it edits.</summary>
    public Guid ItemId { get; }

    /// <summary>Gets the name of the file it writes.</summary>
    public string FileName { get; }

    /// <summary>Gets a token that is cancelled when the job is.</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>Gets a value indicating whether it still runs.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _end is null;
            }
        }
    }

    /// <summary>Gets when it ended; null while it runs.</summary>
    public DateTimeOffset? EndedAt { get; private set; }

    /// <summary>Gets the work, from its start to its end (never faults).</summary>
    internal Task Completion { get; set; } = Task.CompletedTask;

    /// <summary>Says how much is done while it runs (kept below 1 until it is done).</summary>
    /// <param name="fraction">From 0 to 1.</param>
    public void Report(double fraction)
    {
        lock (_lock)
        {
            if (_end is null && double.IsFinite(fraction))
            {
                _progress = Math.Clamp(fraction, 0, 0.99);
            }
        }
    }

    /// <summary>The job as the route answers it.</summary>
    /// <returns>Its status.</returns>
    public JobStatus Status()
    {
        lock (_lock)
        {
            var state = _end is null ? "running" : _end.Error is null ? "done" : "failed";
            var progress = _end is { Error: null } ? 1 : Math.Round(_progress, 3);
            return new JobStatus(Id.ToString("N"), ItemId.ToString("N"), state, progress, _end?.Error, FileName);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _cancellation.Dispose();

    internal void Cancel()
    {
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Pruned meanwhile: it ended long ago.
        }
    }

    internal void Finish(JobEnd end, DateTimeOffset at)
    {
        lock (_lock)
        {
            _end ??= end;
            EndedAt ??= at;
        }
    }
}

/// <summary>
/// The edits running and those that ended in the last hour, in memory only: one at a time per
/// item, at most <see cref="MaxRunning"/> in all. A restart forgets them (and the cleanup deletes
/// what they left).
/// </summary>
public sealed class JobStore
{
    /// <summary>The most edits running at once, on the whole server.</summary>
    public const int MaxRunning = 2;

    /// <summary>How long an ended job is kept, for the app to read how it ended.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    private static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private readonly Dictionary<Guid, EditJob> _jobs = [];
    private readonly TimeProvider _clock;
    private readonly ILogger<JobStore> _logger;

    /// <summary>Creates the store.</summary>
    /// <param name="clock">The time, for how long ended jobs are kept.</param>
    /// <param name="logger">Where a job's unexpected failure is logged.</param>
    public JobStore(TimeProvider clock, ILogger<JobStore> logger)
    {
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Whether an edit of <paramref name="itemId"/> can't start now: one runs for it, or <see cref="MaxRunning"/> run.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>True when busy.</returns>
    public bool IsBusy(Guid itemId)
    {
        lock (_lock)
        {
            Prune();
            return Busy(itemId);
        }
    }

    /// <summary>Whether an edit of <paramref name="itemId"/> runs now (whatever runs for other items).</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>True while one runs.</returns>
    public bool IsRunningFor(Guid itemId)
    {
        lock (_lock)
        {
            return _jobs.Values.Any(j => j.IsRunning && j.ItemId == itemId);
        }
    }

    /// <summary>
    /// Starts <paramref name="work"/> in the background as a job for <paramref name="itemId"/>, unless
    /// that is busy (<see cref="IsBusy"/>). The work is given the job (to report progress) and its token.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="fileName">The name of the file it writes.</param>
    /// <param name="work">The work; an exception from it is a failure (<see cref="JobErrors.FfmpegFailed"/>).</param>
    /// <returns>The job, or null when busy.</returns>
    public EditJob? TryStart(Guid itemId, string fileName, Func<EditJob, CancellationToken, Task<JobEnd>> work)
    {
        lock (_lock)
        {
            Prune();
            if (Busy(itemId))
            {
                return null;
            }

            var job = new EditJob(Guid.NewGuid(), itemId, fileName);
            _jobs.Add(job.Id, job);
            job.Completion = Task.Run(() => RunAsync(job, work));
            return job;
        }
    }

    /// <summary>A job, while it runs or for <see cref="KeepFor"/> after it ended.</summary>
    /// <param name="jobId">The job.</param>
    /// <returns>Its status, or null.</returns>
    public JobStatus? Find(Guid jobId)
    {
        lock (_lock)
        {
            Prune();
            return _jobs.TryGetValue(jobId, out var job) ? job.Status() : null;
        }
    }

    /// <summary>
    /// Cancels a job and waits (up to 30 seconds) for it to stop, which deletes its temporary file.
    /// One that already ended stays as it ended.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>False when there is no such job.</returns>
    public async Task<bool> CancelAsync(Guid jobId)
    {
        EditJob? job;
        lock (_lock)
        {
            Prune();
            _jobs.TryGetValue(jobId, out job);
        }

        if (job is null)
        {
            return false;
        }

        job.Cancel();
        await Settle(job.Completion).ConfigureAwait(false);
        return true;
    }

    /// <summary>Cancels every running job and waits for them to stop (the server is stopping).</summary>
    /// <returns>When they have.</returns>
    public async Task CancelAllAsync()
    {
        List<EditJob> running;
        lock (_lock)
        {
            running = _jobs.Values.Where(j => j.IsRunning).ToList();
        }

        foreach (var job in running)
        {
            job.Cancel();
        }

        await Settle(Task.WhenAll(running.Select(j => j.Completion))).ConfigureAwait(false);
    }

    private static async Task Settle(Task completion)
    {
        try
        {
            await completion.WaitAsync(CancelWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // It still stops, later; the answer doesn't wait for it.
        }
    }

    private bool Busy(Guid itemId)
    {
        var running = _jobs.Values.Where(j => j.IsRunning).ToList();
        return running.Count >= MaxRunning || running.Any(j => j.ItemId == itemId);
    }

    private void Prune()
    {
        var now = _clock.GetUtcNow();
        foreach (var job in _jobs.Values.Where(j => j.EndedAt is { } ended && now - ended >= KeepFor).ToList())
        {
            _jobs.Remove(job.Id);
            job.Dispose();
        }
    }

    private async Task RunAsync(EditJob job, Func<EditJob, CancellationToken, Task<JobEnd>> work)
    {
        JobEnd end;
        try
        {
            end = await work(job, job.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
        {
            end = JobEnd.Cancelled;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Edit {Job} of item {Item} failed", job.Id.ToString("N"), job.ItemId.ToString("N"));
            end = JobEnd.Failed;
        }

        job.Finish(end, _clock.GetUtcNow());
    }
}
