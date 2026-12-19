// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Jobs;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>
/// What the routes do, once the caller is known to be an administrator: list a video's audio
/// tracks, put an upload beside it, delete an external track, start an edit. The rules
/// (README.md): only a video file below a library; files are written and deleted only in its
/// folder, under names EchoText makes; nothing is replaced without being asked; only an external
/// audio file Jellyfin lists for the item is ever deleted; a temporary file goes in every case.
/// </summary>
public sealed class AudioService
{
    /// <summary>The largest upload: 4 GiB.</summary>
    public const long MaxUploadBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>How many uploads may run on the server at once.</summary>
    public const int MaxUploads = 2;

    /// <summary>How many WAVs may stream from the server at once.</summary>
    public const int MaxWaves = 4;

    private const int GateCount = 64;

    private readonly IMediaItems _items;
    private readonly FfmpegTool _ffmpeg;
    private readonly JobStore _jobs;
    private readonly UploadSpool _spool;
    private readonly TempFiles _temps;
    private readonly ILogger<AudioService> _logger;
    private readonly long _maxUploadBytes;
    private readonly object[] _gates = Enumerable.Range(0, GateCount).Select(_ => new object()).ToArray();

    // The uploads running, by item; with an edit's start, under _activity, so neither starts while
    // the other runs for the same item (the security review before 0.2.0).
    private readonly object _activity = new();
    private readonly Dictionary<Guid, int> _uploading = [];
    private int _uploads;
    private int _waves;

    /// <summary>Creates the service.</summary>
    /// <param name="items">Jellyfin's libraries.</param>
    /// <param name="ffmpeg">Jellyfin's FFmpeg.</param>
    /// <param name="jobs">The edits running.</param>
    /// <param name="spool">Where uploads wait.</param>
    /// <param name="temps">The temporary files beside videos.</param>
    /// <param name="logger">Where changes and failures are logged (ids and file names, never a request's content).</param>
    /// <param name="maxUploadBytes">The largest upload (<see cref="MaxUploadBytes"/>; tests use less).</param>
    public AudioService(IMediaItems items, FfmpegTool ffmpeg, JobStore jobs, UploadSpool spool, TempFiles temps, ILogger<AudioService> logger, long maxUploadBytes = MaxUploadBytes)
    {
        _items = items;
        _ffmpeg = ffmpeg;
        _jobs = jobs;
        _spool = spool;
        _temps = temps;
        _logger = logger;
        _maxUploadBytes = maxUploadBytes;
    }

    /// <summary>A video's audio tracks, with the file name of each external one.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The tracks, or <c>not-found</c>.</returns>
    public Outcome<TrackList> List(Guid itemId)
    {
        if (FindVideo(itemId) is not { } video)
        {
            return Refusal.NotFound;
        }

        return new TrackList(video.AudioStreams
            .Select(s => new Track(
                s.Index,
                s.Language,
                s.Title,
                s.Codec,
                s.Channels,
                s.IsExternal,
                s.IsDefault,
                s.IsExternal && !string.IsNullOrEmpty(s.Path) ? Path.GetFileName(s.Path) : null))
            .ToList());
    }

    /// <summary>
    /// Puts an upload beside the video as <c>&lt;video&gt;.&lt;language&gt;[.&lt;title&gt;].mka</c>: the
    /// body is copied to the spool, remuxed (never re-encoded) by FFmpeg into a temporary file beside
    /// the video, and moved into place.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="language">Three lower-case letters.</param>
    /// <param name="title">An optional title.</param>
    /// <param name="replace">Whether a file of that name may be replaced.</param>
    /// <param name="declaredLength">The request's Content-Length, when it has one.</param>
    /// <param name="body">The request's body.</param>
    /// <param name="cancellationToken">The request's end.</param>
    /// <returns>The file's name, or why not.</returns>
    public async Task<Outcome<UploadAnswer>> UploadAsync(Guid itemId, string? language, string? title, bool replace, long? declaredLength, Stream body, CancellationToken cancellationToken)
    {
        if (!TrackNames.IsLanguage(language))
        {
            return Refusal.BadLanguage;
        }

        var titled = TrackNames.CheckTitle(title);
        if (!titled.Ok)
        {
            return Refusal.BadTitle;
        }

        if (FindVideo(itemId) is not { } video)
        {
            return Refusal.NotFound;
        }

        var name = TrackNames.For(video.Path, language!, titled.Title);
        if (!TrackNames.Fits(name) || MediaFolder.Beside(video.Path, name) is not { } target)
        {
            return Refusal.BadTitle;
        }

        if (declaredLength > _maxUploadBytes)
        {
            return Refusal.TooBig;
        }

        if (!replace && Exists(target))
        {
            return Refusal.Exists;
        }

        if (!_spool.HasRoomFor(declaredLength))
        {
            return Refusal.NoSpace;
        }

        if (!TryBeginUpload(video.Id))
        {
            return Refusal.Busy;
        }

        try
        {
            return await ReceiveAndPlaceAsync(video, name, target, language!, titled.Title, replace, body, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndUpload(video.Id);
        }
    }

    private async Task<Outcome<UploadAnswer>> ReceiveAndPlaceAsync(VideoItem video, string name, string target, string language, string? title, bool replace, Stream body, CancellationToken cancellationToken)
    {
        if (_temps.TryCreateBeside(video.Path) is not { } temp)
        {
            return Refusal.ReadOnly;
        }

        try
        {
            using var upload = await _spool.ReceiveAsync(body, _maxUploadBytes, cancellationToken).ConfigureAwait(false);
            if (upload is null)
            {
                return Refusal.TooBig;
            }

            var remux = upload.Length == 0
                ? RunOutcome.Failed
                : await _ffmpeg.RemuxAsync(upload.Path, temp, language, title, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (remux != RunOutcome.Done || !HasContent(temp))
            {
                return Refusal.NotAudio;
            }

            if (Place(video.Id, temp, target, replace) is { } refusal)
            {
                return refusal;
            }

            _logger.LogInformation("Put {File} beside item {Item}", name, video.Id.ToString("N"));
            _items.Refresh(video.Id);
            return new UploadAnswer(name, null);
        }
        finally
        {
            _temps.Delete(temp);
        }
    }

    /// <summary>Deletes an external audio track's file, when Jellyfin lists it for the item and it is beside the video.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The stream's index.</param>
    /// <returns>Null when deleted (or already gone), else why not.</returns>
    public Refusal? Delete(Guid itemId, int index)
    {
        if (FindVideo(itemId) is not { } video || video.AudioStreams.FirstOrDefault(s => s.Index == index) is not { } stream)
        {
            return Refusal.NotFound;
        }

        if (ExternalFile(video, stream) is not { } file)
        {
            return Refusal.NotExternal;
        }

        if (IsUploading(video.Id) || _jobs.IsRunningFor(video.Id))
        {
            return Refusal.Busy;
        }

        lock (Gate(video.Id))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                _logger.LogWarning(e, "Couldn't delete {File} beside item {Item}", Path.GetFileName(file), video.Id.ToString("N"));
                return Refusal.ReadOnly;
            }
        }

        _logger.LogInformation("Deleted {File} beside item {Item}", Path.GetFileName(file), video.Id.ToString("N"));
        _items.Refresh(video.Id);
        return null;
    }

    /// <summary>
    /// Starts an edit of an external audio track (<see cref="EditInput"/>) as a job: FFmpeg writes a
    /// temporary file beside the video, which then becomes a new file, or replaces the edited one.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The stream's index.</param>
    /// <param name="input">The edit; null when the body wasn't one.</param>
    /// <param name="cancellationToken">The request's end (the job itself goes on).</param>
    /// <returns>The job, or why not.</returns>
    public async Task<Outcome<JobStarted>> StartEditAsync(Guid itemId, int index, EditInput? input, CancellationToken cancellationToken)
    {
        if (input is null)
        {
            return Refusal.BadEdit(null);
        }

        if (EditRules.CheckValues(input) is { } badValue)
        {
            return Refusal.BadEdit(badValue);
        }

        var titled = TrackNames.CheckTitle(input.Title);
        if (!titled.Ok)
        {
            return Refusal.BadEdit(nameof(EditInput.Title));
        }

        if (FindVideo(itemId) is not { } video || video.AudioStreams.FirstOrDefault(s => s.Index == index) is not { } stream)
        {
            return Refusal.NotFound;
        }

        if (ExternalFile(video, stream) is not { } source)
        {
            return Refusal.NotExternal;
        }

        if (_jobs.IsBusy(video.Id) || IsUploading(video.Id))
        {
            return Refusal.Busy;
        }

        var probe = await _ffmpeg.ProbeAsync(source, cancellationToken).ConfigureAwait(false);
        var trackMs = probe?.DurationMs ?? (video.RunTimeTicks is > 0 and var ticks ? ticks / TimeSpan.TicksPerMillisecond : null);
        var check = EditRules.Plan(input, trackMs);
        if (check.Plan is not { } plan)
        {
            return Refusal.BadEdit(check.BadField);
        }

        var sourceName = Path.GetFileName(source);
        var language = TrackNames.LanguageFor(stream.Language, video.Path, sourceName);
        var name = TrackNames.ForEdit(video.Path, sourceName, language, titled.Title, input.Replace);
        if (name is null || !TrackNames.Fits(name) || MediaFolder.Beside(video.Path, name) is not { } target)
        {
            return Refusal.BadEdit(nameof(EditInput.Title));
        }

        var replacesSource = MediaFolder.SamePath(target, source);
        if (!replacesSource && Exists(target))
        {
            return Refusal.Exists;
        }

        if (_temps.TryCreateBeside(video.Path) is not { } temp)
        {
            return Refusal.ReadOnly;
        }

        var work = new EditWork(
            video.Id,
            plan,
            AudioEncoding.For(probe?.Codec ?? stream.Codec, probe?.Channels ?? stream.Channels),
            source,
            temp,
            target,
            replacesSource,
            input.Replace,
            language,
            titled.Title ?? (TrackNames.CheckTitle(stream.Title) is { Ok: true, Title: var kept } ? kept : null));
        EditJob? started;
        lock (_activity)
        {
            started = _uploading.ContainsKey(video.Id) ? null : _jobs.TryStart(video.Id, name, (job, token) => EditAsync(job, work, token));
        }

        if (started is null)
        {
            _temps.Delete(temp);
            return Refusal.Busy;
        }

        _logger.LogInformation("Started edit {Job} of {File} beside item {Item}", started.Id.ToString("N"), sourceName, video.Id.ToString("N"));
        return new JobStarted(started.Id.ToString("N"));
    }

    /// <summary>
    /// Where a track's sound is read from, for any audio stream Jellyfin lists for the item: an
    /// embedded one from the video file, the Nth of its audio streams in Jellyfin's order; an
    /// external one from the file Jellyfin lists, when it is inside a library.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="stream">One of its audio streams.</param>
    /// <param name="libraryRoots">The libraries' folders.</param>
    /// <returns>The file and which of its audio streams, or null when the file isn't one EchoText reads.</returns>
    public static WaveSource? WaveSourceOf(VideoItem video, AudioStream stream, IReadOnlyList<string> libraryRoots)
    {
        if (!stream.IsExternal)
        {
            return new WaveSource(Path.GetFullPath(video.Path), video.AudioStreams.Count(s => !s.IsExternal && s.Index < stream.Index));
        }

        if (string.IsNullOrEmpty(stream.Path)
            || !Path.IsPathFullyQualified(stream.Path)
            || !MediaFolder.IsInsideAny(stream.Path, libraryRoots)
            || !File.Exists(stream.Path))
        {
            return null;
        }

        var file = Path.GetFullPath(stream.Path);
        return new WaveSource(file, video.AudioStreams.Count(s =>
            s.IsExternal && s.Index < stream.Index && s.Path is { } path && Path.IsPathFullyQualified(path) && MediaFolder.SamePath(path, file)));
    }

    /// <summary>
    /// Gives a track's sound as a WAV (mono, 16-bit PCM at <paramref name="rate"/>) to
    /// <paramref name="target"/> as Jellyfin's FFmpeg makes it. The answer starts with the first
    /// bytes; if FFmpeg fails before any, it is refused (<c>not-audio</c>); if it fails after, the
    /// answer is broken off.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The stream's index.</param>
    /// <param name="rate">A checked rate (<see cref="WaveRates"/>).</param>
    /// <param name="target">Where the WAV goes.</param>
    /// <param name="cancellationToken">The request's end: FFmpeg is killed at once.</param>
    /// <returns>Null once answered (or when the client went away first), else why not.</returns>
    public async Task<Refusal?> StreamWaveAsync(Guid itemId, int index, int rate, IWaveTarget target, CancellationToken cancellationToken)
    {
        if (FindVideo(itemId) is not { } video
            || video.AudioStreams.FirstOrDefault(s => s.Index == index) is not { } stream
            || WaveSourceOf(video, stream, _items.LibraryRoots()) is not { } source)
        {
            return Refusal.NotFound;
        }

        if (Interlocked.Increment(ref _waves) > MaxWaves)
        {
            Interlocked.Decrement(ref _waves);
            return Refusal.Busy;
        }

        try
        {
            return await StreamAsync(source, rate, target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waves);
        }
    }

    private async Task<Refusal?> StreamAsync(WaveSource source, int rate, IWaveTarget target, CancellationToken cancellationToken)
    {
        var started = false;
        var outcome = await _ffmpeg.WaveAsync(
            source.File,
            source.AudioStream,
            rate,
            async (chunk, token) =>
            {
                if (!started)
                {
                    started = true;
                    target.Begin();
                }

                await target.WriteAsync(chunk, token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        if (!started)
        {
            return outcome == RunOutcome.Cancelled ? null : Refusal.NotAudio;
        }

        if (outcome != RunOutcome.Done)
        {
            target.Break();
        }

        return null;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private bool TryBeginUpload(Guid itemId)
    {
        lock (_activity)
        {
            if (_uploads >= MaxUploads || _uploading.ContainsKey(itemId) || _jobs.IsRunningFor(itemId))
            {
                return false;
            }

            _uploads++;
            _uploading[itemId] = 1;
            return true;
        }
    }

    private void EndUpload(Guid itemId)
    {
        lock (_activity)
        {
            _uploads--;
            _uploading.Remove(itemId);
        }
    }

    private bool IsUploading(Guid itemId)
    {
        lock (_activity)
        {
            return _uploading.ContainsKey(itemId);
        }
    }

    private static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    private static string? ExternalFile(VideoItem video, AudioStream stream) =>
        stream.IsExternal && !string.IsNullOrEmpty(stream.Path) && MediaFolder.IsBeside(video.Path, stream.Path)
            ? Path.GetFullPath(stream.Path)
            : null;

    private VideoItem? FindVideo(Guid itemId)
    {
        if (itemId == Guid.Empty || _items.FindVideo(itemId) is not { } video)
        {
            return null;
        }

        return Path.IsPathFullyQualified(video.Path) && File.Exists(video.Path) && MediaFolder.IsInsideAny(video.Path, _items.LibraryRoots())
            ? video
            : null;
    }

    private object Gate(Guid itemId) => _gates[(uint)itemId.GetHashCode() % GateCount];

    /// <summary>Moves a finished temporary file into place: over the target only when <paramref name="overwrite"/>.</summary>
    private Refusal? Place(Guid itemId, string temp, string target, bool overwrite)
    {
        lock (Gate(itemId))
        {
            if (!overwrite && Exists(target))
            {
                return Refusal.Exists;
            }

            try
            {
                File.Move(temp, target, overwrite);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!overwrite && Exists(target))
                {
                    return Refusal.Exists;
                }

                _logger.LogWarning(e, "Couldn't put {File} beside item {Item}", Path.GetFileName(target), itemId.ToString("N"));
                return Refusal.ReadOnly;
            }
        }
    }

    private async Task<JobEnd> EditAsync(EditJob job, EditWork work, CancellationToken token)
    {
        try
        {
            var outcome = await _ffmpeg.EditAsync(work.Plan, work.Encoding, work.Source, work.Temp, work.Language, work.Title, job.Report, token).ConfigureAwait(false);
            if (outcome != RunOutcome.Done)
            {
                return outcome switch
                {
                    RunOutcome.Cancelled => JobEnd.Cancelled,
                    RunOutcome.TimedOut => JobEnd.TimedOut,
                    _ => JobEnd.Failed,
                };
            }

            token.ThrowIfCancellationRequested();
            if (!HasContent(work.Temp) || Place(work.ItemId, work.Temp, work.Target, work.ReplacesSource) is not null)
            {
                _logger.LogWarning("Edit {Job}'s result couldn't be put in place as {File}", job.Id.ToString("N"), Path.GetFileName(work.Target));
                return JobEnd.Failed;
            }

            if (work.Replace && !work.ReplacesSource)
            {
                lock (Gate(work.ItemId))
                {
                    WorkFiles.TryDelete(work.Source);
                }
            }

            _logger.LogInformation("Edit {Job} wrote {File} beside item {Item}", job.Id.ToString("N"), Path.GetFileName(work.Target), work.ItemId.ToString("N"));
            _items.Refresh(work.ItemId);
            return JobEnd.Done;
        }
        finally
        {
            _temps.Delete(work.Temp);
        }
    }

    /// <summary>Everything an edit's job needs, checked before it starts.</summary>
    private sealed record EditWork(
        Guid ItemId,
        EditPlan Plan,
        AudioEncoding Encoding,
        string Source,
        string Temp,
        string Target,
        bool ReplacesSource,
        bool Replace,
        string Language,
        string? Title);
}

/// <summary>Where a track's sound is read from.</summary>
/// <param name="File">The video file, or the external file.</param>
/// <param name="AudioStream">Which of the file's audio streams, from 0 (FFmpeg's <c>0:a:N</c>).</param>
public sealed record WaveSource(string File, int AudioStream);

/// <summary>Where a track's sound goes: the response, in the routes.</summary>
public interface IWaveTarget
{
    /// <summary>Starts the answer (200, <c>audio/wav</c>), before its first bytes.</summary>
    void Begin();

    /// <summary>Sends the next bytes.</summary>
    /// <param name="chunk">The bytes.</param>
    /// <param name="cancellationToken">The request's end.</param>
    /// <returns>When they are written.</returns>
    Task WriteAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken);

    /// <summary>Breaks the answer off after FFmpeg failed midway, so the client sees it broken, not merely short.</summary>
    void Break();
}
