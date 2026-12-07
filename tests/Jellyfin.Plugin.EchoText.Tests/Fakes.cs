// EchoText — audio tracks beside the video for Jellyfin

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Tracks;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>
/// Jellyfin's libraries, as the tests set them. Every user sees every item but those in
/// <see cref="Hidden"/>; <see cref="Others"/> are items that aren't plain video files;
/// <see cref="Versions"/> are other versions of an item, by media source id.
/// </summary>
public sealed class FakeItems : IMediaItems
{
    public Dictionary<Guid, VideoItem> Videos { get; } = [];

    public HashSet<(Guid Item, Guid User)> Hidden { get; } = [];

    public Dictionary<Guid, UserVideo> Others { get; } = [];

    public Dictionary<(Guid Item, string Source), Guid> Versions { get; } = [];

    public List<string> Roots { get; } = [];

    public List<Guid> Refreshed { get; } = [];

    public VideoItem? FindVideo(Guid itemId) => Videos.GetValueOrDefault(itemId);

    public UserVideo? FindForUser(Guid itemId, string? mediaSourceId, Guid userId)
    {
        var id = itemId;
        if (!string.IsNullOrEmpty(mediaSourceId) && !(Guid.TryParse(mediaSourceId, out var source) && source == itemId)
            && !Versions.TryGetValue((itemId, mediaSourceId), out id))
        {
            return null;
        }

        if (Hidden.Contains((itemId, userId)) || Hidden.Contains((id, userId)))
        {
            return null;
        }

        if (Others.TryGetValue(id, out var other))
        {
            return other;
        }

        return Videos.TryGetValue(id, out var video) ? new UserVideo(id, true, video.Path) : null;
    }

    public IReadOnlyList<string> LibraryRoots() => Roots;

    public void Refresh(Guid itemId)
    {
        lock (Refreshed)
        {
            Refreshed.Add(itemId);
        }
    }
}

/// <summary>Where the fake FFmpeg is.</summary>
public sealed class FakePaths : IFfmpegPaths
{
    public const string Ffmpeg = "/jellyfin/ffmpeg";
    public const string Ffprobe = "/jellyfin/ffprobe";

    public string EncoderPath => Ffmpeg;

    public string ProbePath => Ffprobe;
}

/// <summary>
/// A process runner that plays Jellyfin's ffprobe and FFmpeg: ffprobe answers <see cref="ProbeJson"/>
/// for an audio stream, <see cref="VideoJson"/> for a video stream and <see cref="PacketLines"/> for a
/// keyframe scan; a remux or an edit writes <see cref="Output"/> to its last argument (a <c>file:</c>
/// URL); each can be told to fail, an edit or a scan to time out or to wait until released.
/// </summary>
public sealed class FakeRunner : IProcessRunner
{
    public List<ProcessRun> Runs { get; } = [];

    public string ProbeJson { get; set; } = """{"streams":[{"codec_name":"aac","channels":2}],"format":{"duration":"60.000000"}}""";

    public int ProbeExit { get; set; }

    public int RemuxExit { get; set; }

    public int EditExit { get; set; }

    public bool EditTimesOut { get; set; }

    public byte[] Output { get; set; } = [0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3];

    /// <summary>Gets or sets what the remux checks while it runs (the upload is in the spool then).</summary>
    public Action<ProcessRun>? WhileRemuxing { get; set; }

    /// <summary>Gets or sets a gate an edit waits at, after saying it is halfway, until released or cancelled.</summary>
    public TaskCompletionSource? HoldEdit { get; set; }

    public TaskCompletionSource EditHalfway { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets or sets what a wave writes on standard output, piece by piece.</summary>
    public List<byte[]> WaveChunks { get; set; } = [[(byte)'R', (byte)'I', (byte)'F', (byte)'F'], [1, 2, 3, 4]];

    /// <summary>Gets or sets a wave's exit code: it fails before writing anything, unless <see cref="WaveFailsMidway"/>.</summary>
    public int WaveExit { get; set; }

    /// <summary>Gets or sets a value indicating whether a wave fails after its first piece.</summary>
    public bool WaveFailsMidway { get; set; }

    public string VideoJson { get; set; } = """{"programs":[],"streams":[{"r_frame_rate":"24000/1001","duration":"59.000000"}],"format":{"start_time":"0.000000","duration":"60.000000"}}""";

    public int VideoExit { get; set; }

    /// <summary>Gets or sets the lines a keyframe scan writes: keyframes at 0 and 2.002 s, the last packet at 30 s.</summary>
    public List<string> PacketLines { get; set; } = ["0.000000,K__", "0.041708,___", "2.002000,K__", "N/A,K__", "2.043708,___", "30.000000,___"];

    public int PacketsExit { get; set; }

    public bool PacketsTimeOut { get; set; }

    /// <summary>Gets or sets a gate a keyframe scan waits at, after writing its lines, until released or cancelled.</summary>
    public TaskCompletionSource? HoldPackets { get; set; }

    public TaskCompletionSource PacketsRunning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the most keyframe scans that ran at once.</summary>
    public int MostPacketsAtOnce => _mostPacketsAtOnce;

    private int _packetsNow;
    private int _mostPacketsAtOnce;

    public ProcessRun Last(string kind) => Runs.Last(r => Kind(r) == kind);

    public int Count(string kind)
    {
        lock (Runs)
        {
            return Runs.Count(r => Kind(r) == kind);
        }
    }

    public static string Kind(ProcessRun run) =>
        run.FileName == FakePaths.Ffprobe
            ? run.Arguments.Contains("packet=pts_time,flags") ? "packets" : run.Arguments.Contains("v:0") ? "video" : "probe"
        : run.Arguments.Contains("-filter_complex") ? "edit"
        : run.Arguments.Contains("pipe:1") ? "wave"
        : "remux";

    public async Task<ProcessResult> StreamAsync(ProcessRun run, Func<ReadOnlyMemory<byte>, CancellationToken, Task> onOutput, CancellationToken cancellationToken)
    {
        lock (Runs)
        {
            Runs.Add(run);
        }

        if (WaveExit != 0 && !WaveFailsMidway)
        {
            return new ProcessResult(WaveExit, false, false, "Stream map '0:a:3' matches no streams.");
        }

        foreach (var chunk in WaveChunks)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ProcessResult(-1, false, true, string.Empty);
            }

            await onOutput(chunk, cancellationToken);
            if (WaveFailsMidway)
            {
                return new ProcessResult(1, false, false, "Error while decoding");
            }
        }

        return new ProcessResult(0, false, false, string.Empty);
    }

    public async Task<ProcessResult> RunAsync(ProcessRun run, Action<string>? onOutputLine, CancellationToken cancellationToken)
    {
        lock (Runs)
        {
            Runs.Add(run);
        }

        var output = run.Arguments[^1].StartsWith("file:", StringComparison.Ordinal) ? run.Arguments[^1]["file:".Length..] : null;
        switch (Kind(run))
        {
            case "probe":
                if (ProbeExit != 0)
                {
                    return new ProcessResult(ProbeExit, false, false, "probe failed");
                }

                foreach (var line in ProbeJson.Split('\n'))
                {
                    onOutputLine?.Invoke(line);
                }

                return new ProcessResult(0, false, false, string.Empty);
            case "video":
                if (VideoExit != 0)
                {
                    return new ProcessResult(VideoExit, false, false, "Invalid data found when processing input");
                }

                foreach (var line in VideoJson.Split('\n'))
                {
                    onOutputLine?.Invoke(line);
                }

                return new ProcessResult(0, false, false, string.Empty);
            case "packets":
                return await PacketsAsync(onOutputLine, cancellationToken);
            case "remux":
                WhileRemuxing?.Invoke(run);
                if (RemuxExit != 0)
                {
                    return new ProcessResult(RemuxExit, false, false, "Invalid data found when processing input");
                }

                await File.WriteAllBytesAsync(output!, Output, cancellationToken);
                return new ProcessResult(0, false, false, string.Empty);
            default:
                onOutputLine?.Invoke("out_time_us=30000000");
                onOutputLine?.Invoke("progress=continue");
                EditHalfway.TrySetResult();
                if (HoldEdit is { } hold)
                {
                    try
                    {
                        await hold.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return new ProcessResult(-1, false, true, string.Empty);
                    }
                }

                if (EditTimesOut)
                {
                    return new ProcessResult(-1, true, false, string.Empty);
                }

                if (EditExit != 0)
                {
                    return new ProcessResult(EditExit, false, false, "Error while filtering");
                }

                await File.WriteAllBytesAsync(output!, Output, cancellationToken);
                onOutputLine?.Invoke("progress=end");
                return new ProcessResult(0, false, false, string.Empty);
        }
    }

    private async Task<ProcessResult> PacketsAsync(Action<string>? onOutputLine, CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref _packetsNow);
        int most;
        while (now > (most = Volatile.Read(ref _mostPacketsAtOnce)) && Interlocked.CompareExchange(ref _mostPacketsAtOnce, now, most) != most)
        {
        }

        try
        {
            foreach (var line in PacketLines)
            {
                onOutputLine?.Invoke(line);
            }

            PacketsRunning.TrySetResult();
            if (HoldPackets is { } hold)
            {
                try
                {
                    await hold.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return new ProcessResult(-1, false, true, string.Empty);
                }
            }

            if (PacketsTimeOut)
            {
                return new ProcessResult(-1, true, false, string.Empty);
            }

            return PacketsExit != 0
                ? new ProcessResult(PacketsExit, false, false, "Invalid data found when processing input")
                : new ProcessResult(0, false, false, string.Empty);
        }
        finally
        {
            Interlocked.Decrement(ref _packetsNow);
        }
    }
}

/// <summary>Who asks: a user, or an API key.</summary>
public sealed class FakeAuth : IAuthorizationContext
{
    public Guid Who { get; set; }

    public bool ApiKey { get; set; }

    /// <summary>Gets or sets a value indicating whether an API key comes with <see cref="Who"/> as its user anyway.</summary>
    public bool ApiKeyNamesAUser { get; set; }

    public Task<AuthorizationInfo> GetAuthorizationInfo(HttpContext requestContext) => Task.FromResult(Info());

    public Task<AuthorizationInfo> GetAuthorizationInfo(HttpRequest requestContext) => Task.FromResult(Info());

    private AuthorizationInfo Info() => new()
    {
        IsApiKey = ApiKey,
        User = (ApiKey && !ApiKeyNamesAUser) || Who == Guid.Empty ? null : new User("someone", "provider", "reset") { Id = Who },
    };
}

/// <summary>Who is an administrator.</summary>
public sealed class FakeAdministrators : IAdministrators
{
    public HashSet<Guid> Ids { get; } = [];

    public bool IsAdministrator(Guid userId) => Ids.Contains(userId);
}

/// <summary>
/// A folder EchoText can't write in, really: a deny rule on Windows, no write permission elsewhere.
/// The files named can't be deleted either. Disposing it gives the rights back.
/// </summary>
public sealed class ReadOnlyFolder : IDisposable
{
    private readonly string _folder;
    private readonly string[] _files;

    public ReadOnlyFolder(string folder, params string[] files)
    {
        _folder = folder;
        _files = files;
        if (OperatingSystem.IsWindows())
        {
            Deny(true);
        }
        else
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            Deny(false);
        }
        else
        {
            File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [SupportedOSPlatform("windows")]
    private void Deny(bool on)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var folder = new DirectoryInfo(_folder);
        var rights = folder.GetAccessControl();
        var rule = new FileSystemAccessRule(me, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        if (on)
        {
            rights.AddAccessRule(rule);
        }
        else
        {
            rights.RemoveAccessRule(rule);
        }

        folder.SetAccessControl(rights);
        foreach (var path in _files)
        {
            var file = new FileInfo(path);
            var fileRights = file.GetAccessControl();
            var fileRule = new FileSystemAccessRule(me, FileSystemRights.Delete, AccessControlType.Deny);
            if (on)
            {
                fileRights.AddAccessRule(fileRule);
            }
            else
            {
                fileRights.RemoveAccessRule(fileRule);
            }

            file.SetAccessControl(fileRights);
        }
    }
}
