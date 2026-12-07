// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Tracks;
using static Jellyfin.Plugin.EchoText.Tests.World;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>Uploads: remuxed beside the video, every refusal, and the temporary files gone in every case.</summary>
public sealed class UploadTests : IDisposable
{
    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    private Task<Microsoft.AspNetCore.Mvc.ActionResult<UploadAnswer>> Upload(
        string? language = "spa", string? title = "Latino", bool replace = false, byte[]? body = null, string? item = null, Stream? stream = null, long? length = null)
    {
        var bytes = body ?? new byte[300_000];
        var routes = _world.Routes(body: stream ?? new MemoryStream(bytes), contentLength: length);
        return routes.Upload(item ?? ItemId.ToString("N"), language, title, replace);
    }

    private void NothingLeft()
    {
        Assert.Empty(_world.Leftovers());
        Assert.Empty(_world.Spooled());
        Assert.Empty(_world.Journal());
    }

    [Fact]
    public async Task AnUploadIsRemuxedBesideTheVideo()
    {
        var (status, answer) = Answered(await Upload());
        Assert.Equal(201, status);
        Assert.Equal(new UploadAnswer("Show.S01E01.spa.Latino.mka", null), answer);
        var placed = Path.Combine(_world.Show, "Show.S01E01.spa.Latino.mka");
        Assert.Equal(_world.Runner.Output, await File.ReadAllBytesAsync(placed));
        Assert.Equal([ItemId], _world.Items.Refreshed);
        NothingLeft();
    }

    [Fact]
    public async Task TheBodyWaitsInTheSpoolAsAFileWhileFfmpegCopiesIt()
    {
        var body = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        _world.Runner.WhileRemuxing = run =>
        {
            var input = run.Arguments[run.Arguments.ToList().IndexOf("-i") + 1]["file:".Length..];
            Assert.Equal(_world.Spool.Folder, Path.GetDirectoryName(input));
            Assert.Equal(body, File.ReadAllBytes(input));
            var output = run.Arguments[^1]["file:".Length..];
            Assert.Equal(_world.Show, Path.GetDirectoryName(output));
            Assert.Matches(@"^\.echotext-[0-9a-f]{32}\.tmp$", Path.GetFileName(output));
        };
        Assert.Equal(201, Answered(await Upload(body: body)).Status);
        var remux = _world.Runner.Last("remux");
        Assert.Equal(FakePaths.Ffmpeg, remux.FileName);
        Assert.Contains("copy", remux.Arguments);
        Assert.Equal(["-f", "matroska"], remux.Arguments.SkipLast(1).TakeLast(2));
        NothingLeft();
    }

    [Fact]
    public async Task WithoutATitleTheNameHasOnlyTheLanguage()
    {
        Assert.Equal("Show.S01E01.eng.mka", Answered(await Upload("eng", null)).Value.FileName);
        Assert.Equal("Show.S01E01.eng.mka", Answered(await Upload("eng", "  ", replace: true)).Value.FileName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("es")]
    [InlineData("SPA")]
    [InlineData("../")]
    [InlineData("spa\n")]
    public async Task ALanguageThatIsntThreeLettersIsBadLanguage(string? language)
    {
        Assert.Equal((400, "bad-language", null), Refusal(await Upload(language)));
        NothingLeft();
        Assert.Empty(_world.Runner.Runs);
    }

    [Theory]
    [InlineData("Latino.mka")]
    [InlineData("../../evil")]
    [InlineData("a/b")]
    [InlineData("Latino (fixed)")]
    [InlineData("12345678901234567890123456789012345678901")]
    public async Task ATitleWithOtherCharactersIsBadTitle(string title)
    {
        Assert.Equal((400, "bad-title", null), Refusal(await Upload(title: title)));
        NothingLeft();
    }

    [Fact]
    public async Task ANameTooLongForTheFileSystemIsBadTitle()
    {
        var longVideo = Path.Combine(_world.Show, new string('v', 245) + ".mkv");
        File.WriteAllBytes(longVideo, [1]);
        var id = Guid.NewGuid();
        _world.Items.Videos[id] = new VideoItem(id, longVideo, null, []);
        Assert.Equal((400, "bad-title", null), Refusal(await Upload(title: "Latino", item: id.ToString("N"))));
    }

    [Fact]
    public async Task AnItemThatIsntAVideoFileInALibraryIsNotFound()
    {
        Assert.Equal((404, "not-found", null), Refusal(await Upload(item: Guid.NewGuid().ToString("N"))));
        Assert.Equal((404, "not-found", null), Refusal(await Upload(item: "not-an-id")));
        Assert.Equal((404, "not-found", null), Refusal(await Upload(item: Guid.Empty.ToString("N"))));

        var outside = Guid.NewGuid();
        _world.Items.Videos[outside] = new VideoItem(outside, _world.Outside, null, []);
        Assert.Equal((404, "not-found", null), Refusal(await Upload(item: outside.ToString("N"))));

        var gone = Guid.NewGuid();
        _world.Items.Videos[gone] = new VideoItem(gone, Path.Combine(_world.Show, "gone.mkv"), null, []);
        Assert.Equal((404, "not-found", null), Refusal(await Upload(item: gone.ToString("N"))));

        var relative = Guid.NewGuid();
        _world.Items.Videos[relative] = new VideoItem(relative, "Show/Show.S01E01.mkv", null, []);
        Assert.Equal((404, "not-found", null), Refusal(await Upload(item: relative.ToString("N"))));
        NothingLeft();
    }

    [Fact]
    public async Task AFileOfThatNameIsNeverReplacedUnlessAsked()
    {
        var existing = Path.Combine(_world.Show, "Show.S01E01.spa.Latino.mka");
        File.WriteAllBytes(existing, [42]);
        Assert.Equal((409, "exists", null), Refusal(await Upload()));
        Assert.Equal([42], await File.ReadAllBytesAsync(existing));
        Assert.Empty(_world.Runner.Runs);
        NothingLeft();

        Assert.Equal(201, Answered(await Upload(replace: true)).Status);
        Assert.Equal(_world.Runner.Output, await File.ReadAllBytesAsync(existing));
        NothingLeft();
    }

    [Fact]
    public async Task AFolderOfThatNameIsThereToo()
    {
        Directory.CreateDirectory(Path.Combine(_world.Show, "Show.S01E01.spa.Latino.mka"));
        Assert.Equal((409, "exists", null), Refusal(await Upload()));
    }

    [Fact]
    public async Task AReadOnlyFolderIsReadOnlyAndNothingIsLeftThere()
    {
        using (new ReadOnlyFolder(_world.Show))
        {
            Assert.Equal((409, "read-only", null), Refusal(await Upload()));
        }

        Assert.Empty(_world.Runner.Runs);
        NothingLeft();
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.aac"], _world.Beside());
    }

    [Fact]
    public async Task ADeclaredLengthOver4GiBIsRefusedUnread()
    {
        var unread = new ThrowingStream(0);
        Assert.Equal((413, "too-big", null), Refusal(await Upload(stream: unread, length: MaxUpload + 1)));
        Assert.Equal(0, unread.Reads);
        NothingLeft();
    }

    [Fact]
    public async Task ABodyThatGrowsPastTheLimitIsRefusedAndItsFileDeleted()
    {
        Assert.Equal((413, "too-big", null), Refusal(await Upload(body: new byte[MaxUpload + 1])));
        Assert.Empty(_world.Runner.Runs);
        NothingLeft();
        Assert.Equal(201, Answered(await Upload(body: new byte[MaxUpload])).Status);
    }

    [Fact]
    public void TheLimitIs4GiB() => Assert.Equal(4L * 1024 * 1024 * 1024, AudioService.MaxUploadBytes);

    [Fact]
    public async Task WhatFfmpegCantRemuxIsNotAudio()
    {
        _world.Runner.RemuxExit = 1;
        Assert.Equal((422, "not-audio", null), Refusal(await Upload()));
        NothingLeft();
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.aac"], _world.Beside());
        Assert.Empty(_world.Items.Refreshed);
    }

    [Fact]
    public async Task AnEmptyBodyIsNotAudio()
    {
        Assert.Equal((422, "not-audio", null), Refusal(await Upload(body: [])));
        Assert.Empty(_world.Runner.Runs);
        NothingLeft();
    }

    [Fact]
    public async Task AnUploadCutShortLeavesNothing()
    {
        await Assert.ThrowsAsync<IOException>(() => Upload(stream: new ThrowingStream(200_000)));
        Assert.Empty(_world.Runner.Runs);
        NothingLeft();
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.aac"], _world.Beside());
    }

    [Fact]
    public async Task TheLeftoversOfACrashAreCleanedAtStartup()
    {
        // As if the server had stopped mid-upload: a temporary file beside the video, an upload in the spool.
        var temp = _world.Temps.TryCreateBeside(_world.Video)!;
        Directory.CreateDirectory(_world.Spool.Folder);
        await File.WriteAllBytesAsync(Path.Combine(_world.Spool.Folder, "x.upload"), [1]);
        var stranger = Path.Combine(_world.Show, ".echotext-notours.tmp");
        await File.WriteAllBytesAsync(stranger, [1]);
        await File.WriteAllTextAsync(Path.Combine(_world.Temps.JournalFolder, "forged.path"), _world.External);

        await new WorkCleanup(_world.Spool, _world.Temps, _world.Jobs, _world.KeyframeStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkCleanup>.Instance).StartAsync(CancellationToken.None);

        Assert.False(File.Exists(temp));
        Assert.Empty(_world.Spooled());
        Assert.Empty(_world.Journal());
        // Only what the journal names, and only EchoText's own temporary names.
        Assert.True(File.Exists(stranger));
        Assert.True(File.Exists(_world.External));
    }

    /// <summary>A body that fails after <c>failAfter</c> bytes (the client went away).</summary>
    private sealed class ThrowingStream(int failAfter) : Stream
    {
        private int _given;

        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            if (_given >= failAfter)
            {
                throw new IOException("The client went away.");
            }

            var n = Math.Min(count, failAfter - _given);
            _given += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
