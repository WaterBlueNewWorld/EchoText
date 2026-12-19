// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Jobs;
using Jellyfin.Plugin.EchoText.Keyframes;
using Jellyfin.Plugin.EchoText.Tracks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>
/// A library on disk (a temporary folder) with one episode, its tracks as Jellyfin would list them,
/// EchoText's services on fakes (the keyframes' cache in the temporary folder too), and its controller
/// as an administrator, a member or an API key.
/// </summary>
public sealed class World : IDisposable
{
    public const long MaxUpload = 1_000_000;

    public static readonly Guid ItemId = Guid.Parse("53fe3ffa6d8311e4b1f6b17b0ce84038");
    public static readonly Guid Admin = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    public static readonly Guid Member = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    public World()
    {
        Root = Path.Combine(Path.GetTempPath(), "echotext-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Show, "extras"));
        Directory.CreateDirectory(Path.Combine(Root, "elsewhere"));
        File.WriteAllBytes(Video, [1, 2, 3]);
        File.WriteAllBytes(External, [4, 5, 6]);
        File.WriteAllBytes(Nested, [7, 8, 9]);
        File.WriteAllBytes(Outside, [10]);
        Items.Roots.Add(Library);
        Items.Videos[ItemId] = new VideoItem(ItemId, Video, TimeSpan.FromMinutes(1).Ticks, Streams);
        Admins.Ids.Add(Admin);
        Jobs = new JobStore(Clock, NullLogger<JobStore>.Instance);
        Spool = new UploadSpool(Path.Combine(Data, "uploads"), _ => FreeBytes);
        Temps = new TempFiles(Path.Combine(Data, "pending"));
        Audio = new AudioService(
            Items,
            new FfmpegTool(new FakePaths(), Runner, NullLogger<FfmpegTool>.Instance),
            Jobs,
            Spool,
            Temps,
            NullLogger<AudioService>.Instance,
            MaxUpload);
        KeyframeStore = NewKeyframeStore();
        KeyframeService = new KeyframeService(Items, KeyframeStore);
    }

    public string Root { get; }

    public string Library => Path.Combine(Root, "library");

    public string Show => Path.Combine(Library, "Show");

    public string Video => Path.Combine(Show, "Show.S01E01.mkv");

    /// <summary>Gets the external track beside the video (index 2).</summary>
    public string External => Path.Combine(Show, "Show.S01E01.spa.aac");

    /// <summary>Gets an external track Jellyfin lists from a folder below the video's (index 3).</summary>
    public string Nested => Path.Combine(Show, "extras", "Show.S01E01.eng.mka");

    /// <summary>Gets an external track Jellyfin lists from outside the libraries (index 5).</summary>
    public string Outside => Path.Combine(Root, "elsewhere", "Show.S01E01.fra.mka");

    public string Data => Path.Combine(Root, "data");

    /// <summary>Gets the tracks: 1 and 4 inside the video, 2 beside it, 3 in a folder below, 5 outside the libraries.</summary>
    public IReadOnlyList<AudioStream> Streams =>
    [
        new AudioStream(1, "eng", null, "eac3", 6, false, true, null),
        new AudioStream(2, "spa", "Latino", "aac", 2, true, false, External),
        new AudioStream(3, "eng", null, "aac", 2, true, false, Nested),
        new AudioStream(4, "jpn", "Commentary", "ac3", 2, false, false, null),
        new AudioStream(5, "fra", null, "aac", 2, true, false, Outside),
    ];

    public FakeItems Items { get; } = new();

    public FakeRunner Runner { get; } = new();

    public FakeClock Clock { get; } = new();

    public FakeAuth Auth { get; } = new();

    public FakeAdministrators Admins { get; } = new();

    public JobStore Jobs { get; }

    public UploadSpool Spool { get; }

    /// <summary>Gets or sets what the spool's disk has free; null: unknown (as when it can't be read).</summary>
    public long? FreeBytes { get; set; }

    public TempFiles Temps { get; }

    public AudioService Audio { get; }

    public KeyframeStore KeyframeStore { get; private set; }

    public KeyframeService KeyframeService { get; private set; }

    /// <summary>Gets the keyframes' cache folder.</summary>
    public string KeyframeFolder => Path.Combine(Root, "cache", "echotext", "keyframes");

    /// <summary>A keyframe store on the same cache folder, as after a restart.</summary>
    public KeyframeStore NewKeyframeStore() => new(
        new FfmpegTool(new FakePaths(), Runner, NullLogger<FfmpegTool>.Instance),
        new KeyframeCache(KeyframeFolder),
        Clock,
        NullLogger<KeyframeStore>.Instance);

    /// <summary>Starts again with a new keyframe store on the same cache: nothing in memory, the cache's files kept.</summary>
    public void Restart()
    {
        KeyframeStore = NewKeyframeStore();
        KeyframeService = new KeyframeService(Items, KeyframeStore);
    }

    /// <summary>The controller, as <paramref name="who"/> (an administrator by default).</summary>
    public EchoTextController Routes(Guid? who = null, bool apiKey = false, Stream? body = null, long? contentLength = null)
    {
        Auth.Who = who ?? Admin;
        Auth.ApiKey = apiKey;
        var context = new DefaultHttpContext();
        context.Request.Body = body ?? Stream.Null;
        context.Request.ContentLength = contentLength;
        context.Response.Body = new MemoryStream();
        return new EchoTextController(Audio, Jobs, KeyframeService, Admins, Auth) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    /// <summary>EchoText's temporary files left beside the video.</summary>
    public string[] Leftovers() => Directory.GetFiles(Show, ".echotext-*");

    /// <summary>Uploads left in the spool.</summary>
    public string[] Spooled() => Directory.Exists(Spool.Folder) ? Directory.GetFiles(Spool.Folder) : [];

    /// <summary>Entries left in the journal of temporary files.</summary>
    public string[] Journal() => Directory.Exists(Temps.JournalFolder) ? Directory.GetFiles(Temps.JournalFolder) : [];

    /// <summary>The files beside the video, by name.</summary>
    public string[] Beside() => Directory.GetFiles(Show).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
            // A test left a file open; the system's temporary folder takes care of it.
        }
    }

    /// <summary>A refusal's status, code and field.</summary>
    public static (int Status, string Error, string? Field) Refusal(IActionResult? result)
    {
        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        var body = Assert.IsType<RefusalBody>(refused.Value);
        return (refused.StatusCode!.Value, body.Error, body.Field);
    }

    /// <summary>A refusal's status, code and field.</summary>
    public static (int Status, string Error, string? Field) Refusal<T>(ActionResult<T> result) => Refusal(result.Result);

    /// <summary>An answer's status and value.</summary>
    public static (int Status, T Value) Answered<T>(ActionResult<T> result)
    {
        if (result.Value is { } direct)
        {
            return (200, direct);
        }

        var answered = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        return (answered.StatusCode ?? 200, Assert.IsType<T>(answered.Value));
    }
}
