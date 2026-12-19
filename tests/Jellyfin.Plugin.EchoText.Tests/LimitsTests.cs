// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Tracks;
using static Jellyfin.Plugin.EchoText.Tests.World;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>
/// What can't pile up (the security review before 0.2.0): uploads and WAVs on the server, one item's
/// uploads, deletes and edits at once, and an upload the spool's disk has no room for.
/// </summary>
public sealed class LimitsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    /// <summary>A request body that gives its first bytes, then waits for <see cref="Release"/>.</summary>
    private sealed class HeldBody : Stream
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _gave;

        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Release() => _gate.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_gave)
            {
                _gave = true;
                buffer.Span[..1000].Fill(7);
                Reading.TrySetResult();
                return 1000;
            }

            await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A WAV's client that takes the first bytes, then waits for <see cref="Release"/>.</summary>
    private sealed class HeldTarget : IWaveTarget
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public void Begin() => Begun.TrySetResult();

        public Task WriteAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken) => _gate.Task.WaitAsync(cancellationToken);

        public void Break()
        {
        }
    }

    private Guid AnotherVideo(int episode)
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(_world.Show, $"Show.S01E0{episode}.mkv");
        File.WriteAllBytes(path, [1, 2, (byte)episode]);
        _world.Items.Videos[id] = new VideoItem(id, path, TimeSpan.FromMinutes(1).Ticks, []);
        return id;
    }

    private (Task<Microsoft.AspNetCore.Mvc.ActionResult<UploadAnswer>> Upload, HeldBody Body) HeldUpload(Guid item)
    {
        var body = new HeldBody();
        return (_world.Routes(body: body).Upload(item.ToString("N"), "spa", null, false), body);
    }

    private async Task<(int Status, string Error, string? Field)> Upload(Guid? item = null, long? length = null) =>
        Refusal(await _world.Routes(body: new MemoryStream(new byte[300]), contentLength: length).Upload((item ?? ItemId).ToString("N"), "spa", "Other", false));

    [Fact]
    public async Task AThirdUploadOnTheServerIsBusyWhileTwoRun()
    {
        Assert.Equal(2, AudioService.MaxUploads);
        var first = HeldUpload(ItemId);
        var second = HeldUpload(AnotherVideo(2));
        try
        {
            await Task.WhenAll(first.Body.Reading.Task, second.Body.Reading.Task).WaitAsync(Wait);
            Assert.Equal((409, "busy", null), await Upload(AnotherVideo(3)));
        }
        finally
        {
            first.Body.Release();
            second.Body.Release();
        }

        Assert.Equal(201, Answered(await first.Upload.WaitAsync(Wait)).Status);
        Assert.Equal(201, Answered(await second.Upload.WaitAsync(Wait)).Status);
        Assert.Equal(201, Answered(await _world.Routes(body: new MemoryStream(new byte[300])).Upload(AnotherVideo(4).ToString("N"), "spa", null, false)).Status);
    }

    [Fact]
    public async Task WhileAnItemsUploadRunsAnotherUploadADeleteAndAnEditOfItAreBusy()
    {
        var held = HeldUpload(ItemId);
        try
        {
            await held.Body.Reading.Task.WaitAsync(Wait);
            Assert.Equal((409, "busy", null), await Upload());
            Assert.Equal((409, "busy", null), Refusal(await _world.Routes().DeleteTrack(ItemId.ToString("N"), "2")));
            Assert.Equal((409, "busy", null), Refusal(await _world.Routes().Edit(ItemId.ToString("N"), "2", new EditInput { OffsetMs = 100 })));
            Assert.True(File.Exists(_world.External));
        }
        finally
        {
            held.Body.Release();
        }

        Assert.Equal(201, Answered(await held.Upload.WaitAsync(Wait)).Status);
        Assert.Equal(204, Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(await _world.Routes().DeleteTrack(ItemId.ToString("N"), "2")).StatusCode);
    }

    [Fact]
    public async Task WhileAnItemsEditRunsAnUploadAndADeleteOfItAreBusy()
    {
        _world.Runner.HoldEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (status, job) = Answered(await _world.Routes().Edit(ItemId.ToString("N"), "2", new EditInput { OffsetMs = 100, Title = "Fixed" }));
        Assert.Equal(202, status);
        try
        {
            await _world.Runner.EditHalfway.Task.WaitAsync(Wait);
            Assert.Equal((409, "busy", null), await Upload());
            Assert.Equal((409, "busy", null), Refusal(await _world.Routes().DeleteTrack(ItemId.ToString("N"), "2")));
            // Another item's upload doesn't wait for it.
            Assert.Equal(201, Answered(await _world.Routes(body: new MemoryStream(new byte[300])).Upload(AnotherVideo(2).ToString("N"), "spa", null, false)).Status);
        }
        finally
        {
            _world.Runner.HoldEdit.TrySetResult();
        }

        var deadline = DateTime.UtcNow + Wait;
        while (_world.Jobs.Find(Guid.Parse(job.JobId)) is { State: "running" })
        {
            Assert.True(DateTime.UtcNow < deadline, "The edit didn't end.");
            await Task.Delay(10);
        }

        Assert.Equal(201, Answered(await _world.Routes(body: new MemoryStream(new byte[300])).Upload(ItemId.ToString("N"), "spa", "Other", false)).Status);
    }

    [Fact]
    public async Task AFifthWaveOnTheServerIsBusyWhileFourStream()
    {
        Assert.Equal(4, AudioService.MaxWaves);
        var targets = Enumerable.Range(0, 4).Select(_ => new HeldTarget()).ToList();
        var running = targets.Select(t => _world.Audio.StreamWaveAsync(ItemId, 2, 8000, t, CancellationToken.None)).ToList();
        var fifth = new HeldTarget();
        try
        {
            await Task.WhenAll(targets.Select(t => t.Begun.Task)).WaitAsync(Wait);
            // Answered at once: a fifth that streamed would wait at its client until the end.
            var refused = await _world.Audio.StreamWaveAsync(ItemId, 2, 8000, fifth, CancellationToken.None).WaitAsync(Wait);
            Assert.Equal(Tracks.Refusal.Busy, refused);
        }
        finally
        {
            targets.ForEach(t => t.Release());
            fifth.Release();
        }

        Assert.All(await Task.WhenAll(running).WaitAsync(Wait), Assert.Null);
        var after = new HeldTarget();
        after.Release();
        Assert.Null(await _world.Audio.StreamWaveAsync(ItemId, 2, 8000, after, CancellationToken.None));
    }

    [Fact]
    public async Task AnUploadTheSpoolsDiskHasNoRoomForIsRefusedUnread()
    {
        _world.FreeBytes = UploadSpool.MarginBytes + 299;
        Assert.Equal((507, "no-space", null), await Upload(length: 300));
        Assert.Empty(_world.Spooled());

        // Without a length, the margin alone.
        _world.FreeBytes = UploadSpool.MarginBytes - 1;
        Assert.Equal((507, "no-space", null), await Upload());

        _world.FreeBytes = UploadSpool.MarginBytes + 300;
        Assert.Equal(201, Answered(await _world.Routes(body: new MemoryStream(new byte[300]), contentLength: 300).Upload(ItemId.ToString("N"), "spa", "Other", false)).Status);
    }

    [Fact]
    public void TheFreeSpaceOfARealFolderIsRead() =>
        Assert.True(UploadSpool.FreeBytesAt(_world.Root) > 0);

    [Fact]
    public async Task AJournalThatCantBeWrittenIsReadOnlyNotAnError()
    {
        Directory.CreateDirectory(_world.Data);
        File.WriteAllText(Path.Combine(_world.Data, "pending"), "not a folder");
        Assert.Equal((409, "read-only", null), await Upload());
        Assert.Empty(_world.Leftovers());
    }
}
