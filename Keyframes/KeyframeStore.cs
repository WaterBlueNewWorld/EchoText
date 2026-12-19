// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Tracks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText.Keyframes;

/// <summary>What a request for keyframes comes to: the keyframes, how far their scan is, or why not.</summary>
public sealed class KeyframeReply
{
    private KeyframeReply(KeyframesAnswer? keyframes, double? progress, Refusal? refusal)
    {
        Keyframes = keyframes;
        Progress = progress;
        Refusal = refusal;
    }

    /// <summary>Gets the keyframes (<c>200</c>); null otherwise.</summary>
    public KeyframesAnswer? Keyframes { get; }

    /// <summary>Gets how far the scan is, from 0 to 1, while it runs or waits (<c>202</c>); null otherwise.</summary>
    public double? Progress { get; }

    /// <summary>Gets why not; null otherwise.</summary>
    public Refusal? Refusal { get; }

    /// <summary>A refusal.</summary>
    /// <param name="refusal">Why not.</param>
    public static implicit operator KeyframeReply(Refusal refusal) => Refused(refusal);

    /// <summary>The keyframes.</summary>
    /// <param name="keyframes">The answer.</param>
    /// <returns>The reply.</returns>
    public static KeyframeReply Done(KeyframesAnswer keyframes) => new(keyframes, null, null);

    /// <summary>A scan that runs or waits its turn.</summary>
    /// <param name="progress">How far it is.</param>
    /// <returns>The reply.</returns>
    public static KeyframeReply Scanning(double progress) => new(null, progress, null);

    /// <summary>A refusal.</summary>
    /// <param name="refusal">Why not.</param>
    /// <returns>The reply.</returns>
    public static KeyframeReply Refused(Refusal refusal) => new(null, null, refusal);
}

/// <summary>
/// Videos' keyframes, read by Jellyfin's ffprobe in the background and kept. The first request for a
/// file starts its scan; later ones share it (never a second scan of one file) and are told how far
/// it is. One scan runs at a time on the whole server; the others wait their turn. A scan first asks
/// ffprobe for the video stream's frame rate and the container's start time and length, then reads
/// every packet of the first video stream (at most <see cref="FfmpegTool.KeyframeScanTimeout"/>).
/// What it finds is kept in the cache folder, with a few entries in memory in front, and used only
/// while the file's path, size and last change still match. A failed scan is remembered for
/// <see cref="FailureKeptFor"/>, so the app stops asking; then the next request tries again.
/// </summary>
public sealed class KeyframeStore
{
    /// <summary>How long a failed scan is remembered before the file is read again.</summary>
    public static readonly TimeSpan FailureKeptFor = TimeSpan.FromMinutes(10);

    /// <summary>How many files' answers are kept in memory, in front of the cache's files.</summary>
    public const int MemoryEntries = 32;

    /// <summary>
    /// How many scans may run or wait on the server at once; past that a new one is refused
    /// (<c>busy</c>), so a user can't queue a scan of every file in the libraries.
    /// </summary>
    public const int MaxScans = 4;

    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private readonly Dictionary<Guid, Scan> _scans = [];
    private readonly Dictionary<Guid, Failure> _failures = [];
    private readonly Dictionary<Guid, Remembered> _memory = [];
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly FfmpegTool _ffmpeg;
    private readonly KeyframeCache _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<KeyframeStore> _logger;
    private long _uses;

    /// <summary>Creates the store.</summary>
    /// <param name="ffmpeg">Jellyfin's ffprobe.</param>
    /// <param name="cache">Where answers are kept on disk.</param>
    /// <param name="clock">The time, for how long a failure is remembered.</param>
    /// <param name="logger">Where scans and their failures are logged (ids and file names only).</param>
    public KeyframeStore(FfmpegTool ffmpeg, KeyframeCache cache, TimeProvider clock, ILogger<KeyframeStore> logger)
    {
        _ffmpeg = ffmpeg;
        _cache = cache;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// The keyframes of an item's video file, if they are known for the file as it is now; otherwise
    /// how far its scan is (starting it when none runs), or why not: <c>not-file</c> when the file is
    /// gone, <c>not-video</c> when it has no video stream, <c>keyframes-failed</c> when its scan failed
    /// less than <see cref="FailureKeptFor"/> ago.
    /// </summary>
    /// <param name="itemId">The item whose file it is (the key of the cache).</param>
    /// <param name="path">The video file's full path.</param>
    /// <returns>The reply.</returns>
    public KeyframeReply Get(Guid itemId, string path)
    {
        if (FileStamp.Of(path) is not { } stamp)
        {
            return Refusal.NotFile;
        }

        lock (_lock)
        {
            if (FromMemory(itemId, path, stamp) is { } known)
            {
                return Reply(known);
            }
        }

        var kept = _cache.Read(itemId, path, stamp);
        lock (_lock)
        {
            if (kept is not null)
            {
                Remember(itemId, kept);
                return Reply(kept);
            }

            // A scan may have ended since the first look.
            if (FromMemory(itemId, path, stamp) is { } known)
            {
                return Reply(known);
            }

            if (_scans.TryGetValue(itemId, out var running))
            {
                return KeyframeReply.Scanning(running.Progress);
            }

            var now = _clock.GetUtcNow();
            if (_failures.TryGetValue(itemId, out var failure) && failure.Stamp == stamp && now - failure.At < FailureKeptFor)
            {
                return Refusal.KeyframesFailed;
            }

            foreach (var old in _failures.Where(f => now - f.Value.At >= FailureKeptFor || f.Key == itemId).Select(f => f.Key).ToList())
            {
                _failures.Remove(old);
            }

            if (_scans.Count >= MaxScans)
            {
                return Refusal.Busy;
            }

            var scan = new Scan(itemId, path, stamp);
            _scans.Add(itemId, scan);
            scan.Completion = Task.Run(() => RunAsync(scan));
            return KeyframeReply.Scanning(0);
        }
    }

    /// <summary>Stops the scans running and waiting (the server is stopping), and waits for them to end.</summary>
    /// <returns>When they have (or after 30 seconds).</returns>
    public async Task StopAsync()
    {
        // Outside the lock: what the cancellation wakes may take it. A scan started after this ends at once.
        _stopping.Cancel();
        Task[] running;
        lock (_lock)
        {
            running = _scans.Values.Select(s => s.Completion).ToArray();
        }

        try
        {
            await Task.WhenAll(running).WaitAsync(StopWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // They still stop, later; the server doesn't wait for them.
        }
    }

    /// <summary>When the scans running now have ended (for the tests).</summary>
    /// <returns>A task that ends with them.</returns>
    internal Task ScansEnded()
    {
        lock (_lock)
        {
            return Task.WhenAll(_scans.Values.Select(s => s.Completion).ToArray());
        }
    }

    private static KeyframeReply Reply(KeyframeEntry entry) =>
        entry.NotVideo ? Refusal.NotVideo : KeyframeReply.Done(new KeyframesAnswer(entry.Keyframes, entry.FrameRate, entry.DurationMs));

    private KeyframeEntry? FromMemory(Guid itemId, string path, FileStamp stamp)
    {
        if (!_memory.TryGetValue(itemId, out var remembered) || !remembered.Entry.IsFor(path, stamp))
        {
            return null;
        }

        _memory[itemId] = remembered with { LastUse = ++_uses };
        return remembered.Entry;
    }

    private void Remember(Guid itemId, KeyframeEntry entry)
    {
        _memory[itemId] = new Remembered(entry, ++_uses);
        if (_memory.Count > MemoryEntries)
        {
            _memory.Remove(_memory.MinBy(m => m.Value.LastUse).Key);
        }
    }

    private async Task RunAsync(Scan scan)
    {
        KeyframeEntry? found = null;
        var failed = false;
        try
        {
            await _turn.WaitAsync(_stopping.Token).ConfigureAwait(false);
            try
            {
                found = await ScanAsync(scan, _stopping.Token).ConfigureAwait(false);
                failed = found is null;
            }
            finally
            {
                _turn.Release();
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // The server is stopping: nothing is remembered.
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The keyframe scan of item {Item} failed", scan.ItemId.ToString("N"));
            failed = true;
        }

        if (found is not null)
        {
            try
            {
                _cache.Write(scan.ItemId, found);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Kept in memory still; read again after a restart.
                _logger.LogWarning(e, "Couldn't keep the keyframes of item {Item} in the cache", scan.ItemId.ToString("N"));
            }
        }

        lock (_lock)
        {
            if (found is not null)
            {
                Remember(scan.ItemId, found);
            }
            else if (failed)
            {
                _failures[scan.ItemId] = new Failure(scan.Stamp, _clock.GetUtcNow());
            }

            _scans.Remove(scan.ItemId);
        }
    }

    /// <summary>The scan itself, once it is its turn: null when ffprobe failed or took too long.</summary>
    private async Task<KeyframeEntry?> ScanAsync(Scan scan, CancellationToken token)
    {
        var video = await _ffmpeg.ProbeVideoAsync(scan.Path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (video is null)
        {
            return null;
        }

        if (!video.HasVideo)
        {
            _logger.LogInformation("{File} of item {Item} has no video stream, so no keyframes", Path.GetFileName(scan.Path), scan.ItemId.ToString("N"));
            return KeyframeEntry.For(scan.Path, scan.Stamp) with { NotVideo = true };
        }

        var collector = new KeyframeCollector(video.StartSeconds, video.DurationMs);
        scan.Collector = collector;
        var outcome = await _ffmpeg.ScanPacketsAsync(scan.Path, collector.Add, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (outcome != RunOutcome.Done)
        {
            return null;
        }

        var keyframes = collector.Keyframes();
        _logger.LogInformation("Read {Count} keyframes of {File} of item {Item}", keyframes.Length, Path.GetFileName(scan.Path), scan.ItemId.ToString("N"));
        return KeyframeEntry.For(scan.Path, scan.Stamp) with
        {
            Keyframes = keyframes,
            FrameRate = video.FrameRate,
            DurationMs = video.DurationMs,
        };
    }

    /// <summary>One file's scan, running or waiting its turn.</summary>
    private sealed class Scan(Guid itemId, string path, FileStamp stamp)
    {
        private KeyframeCollector? _collector;

        public Guid ItemId { get; } = itemId;

        public string Path { get; } = path;

        public FileStamp Stamp { get; } = stamp;

        public KeyframeCollector? Collector
        {
            get => Volatile.Read(ref _collector);
            set => Volatile.Write(ref _collector, value);
        }

        public double Progress => Collector?.Progress ?? 0;

        public Task Completion { get; set; } = Task.CompletedTask;
    }

    /// <summary>A failed scan: of the file as it was, and when.</summary>
    private sealed record Failure(FileStamp Stamp, DateTimeOffset At);

    /// <summary>An answer in memory, and when it was last used (a count, for dropping the least used).</summary>
    private sealed record Remembered(KeyframeEntry Entry, long LastUse);
}
