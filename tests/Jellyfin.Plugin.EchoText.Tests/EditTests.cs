// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Jobs;
using Jellyfin.Plugin.EchoText.Tracks;
using Microsoft.AspNetCore.Mvc;
using static Jellyfin.Plugin.EchoText.Tests.World;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>Edits: the job, the file it writes or replaces, its refusals, and its temporary file gone in every case.</summary>
public sealed class EditTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    private static EditInput Fix(string? title = "Fixed", bool replace = false) => new() { OffsetMs = -1200, Tempo = 0.95904, Title = title, Replace = replace };

    private Task<ActionResult<JobStarted>> Edit(EditInput? input, string index = "2", string? item = null) =>
        _world.Routes().Edit(item ?? ItemId.ToString("N"), index, input);

    private Task<JobStatus> Finished(ActionResult<JobStarted> started)
    {
        var (status, job) = Answered(started);
        Assert.Equal(202, status);
        return Finished(job.JobId);
    }

    private async Task<JobStatus> Finished(string jobId)
    {
        var id = Guid.Parse(jobId);
        var deadline = DateTime.UtcNow + Wait;
        while (_world.Jobs.Find(id) is { State: "running" })
        {
            Assert.True(DateTime.UtcNow < deadline, "The job didn't end.");
            await Task.Delay(10);
        }

        return _world.Jobs.Find(id)!;
    }

    private void NothingLeft()
    {
        Assert.Empty(_world.Leftovers());
        Assert.Empty(_world.Journal());
    }

    [Fact]
    public async Task AnEditWritesANewFileBesideTheOld()
    {
        var job = await Finished(await Edit(Fix()));
        Assert.Equal(("done", 1.0, null, "Show.S01E01.spa.Fixed.mka"), (job.State, job.Progress, job.Error, job.FileName));
        Assert.Equal(ItemId.ToString("N"), job.ItemId);
        Assert.Equal(_world.Runner.Output, await File.ReadAllBytesAsync(Path.Combine(_world.Show, "Show.S01E01.spa.Fixed.mka")));
        Assert.Equal([4, 5, 6], await File.ReadAllBytesAsync(_world.External));
        Assert.Equal([ItemId], _world.Items.Refreshed);
        NothingLeft();
    }

    [Fact]
    public async Task FfmpegGetsTheGraphTheEncodingAndTheTrack()
    {
        _world.Runner.ProbeJson = """{"streams":[{"codec_name":"eac3","channels":6}],"format":{"duration":"60.000"}}""";
        await Finished(await Edit(Fix()));
        var probe = _world.Runner.Last("probe");
        Assert.Equal("file:" + _world.External, probe.Arguments[^1]);
        var edit = _world.Runner.Last("edit").Arguments.ToList();
        Assert.Equal("file:" + _world.External, edit[edit.IndexOf("-i") + 1]);
        Assert.Equal("[0:a:0]atempo=0.95904,atrim=start=1.200,asetpts=PTS-STARTPTS[out]", edit[edit.IndexOf("-filter_complex") + 1]);
        Assert.Equal("eac3", edit[edit.IndexOf("-c:a") + 1]);
        Assert.Equal("6", edit[edit.IndexOf("-ac") + 1]);
        Assert.Contains("language=spa", edit);
        Assert.Contains("title=Fixed", edit);
        Assert.Equal(TimeSpan.FromMinutes(30), _world.Runner.Last("edit").Timeout);
    }

    [Fact]
    public async Task ARunningJobSaysHowFarItIs()
    {
        _world.Runner.HoldEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (_, started) = Answered(await Edit(Fix()));
        await _world.Runner.EditHalfway.Task.WaitAsync(Wait);
        var (status, job) = Answered(await _world.Routes().Job(started.JobId));
        Assert.Equal(200, status);
        // 30 s written of the 61.362 s expected: 60 s at 0.95904 is 62.562 s, then 1.2 s earlier.
        Assert.Equal(("running", 0.489), (job.State, job.Progress));
        _world.Runner.HoldEdit.SetResult();
        Assert.Equal("done", (await Finished(started.JobId)).State);
    }

    [Fact]
    public async Task ReplacingKeepsTheNameInMatroskaAndRemovesTheOld()
    {
        var job = await Finished(await Edit(Fix(title: null, replace: true)));
        Assert.Equal(("done", "Show.S01E01.spa.mka"), (job.State, job.FileName));
        Assert.False(File.Exists(_world.External));
        Assert.Equal(_world.Runner.Output, await File.ReadAllBytesAsync(Path.Combine(_world.Show, "Show.S01E01.spa.mka")));
        NothingLeft();
    }

    [Fact]
    public async Task ReplacingAnMkaSwapsItInPlace()
    {
        var mka = Path.Combine(_world.Show, "Show.S01E01.spa.Latino.mka");
        File.Move(_world.External, mka);
        _world.Items.Videos[ItemId] = _world.Items.Videos[ItemId] with { AudioStreams = [new AudioStream(2, "spa", "Latino", "aac", 2, true, false, mka)] };
        var job = await Finished(await Edit(Fix(title: null, replace: true)));
        Assert.Equal(("done", "Show.S01E01.spa.Latino.mka"), (job.State, job.FileName));
        Assert.Equal(_world.Runner.Output, await File.ReadAllBytesAsync(mka));
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.Latino.mka"], _world.Beside());
        NothingLeft();
    }

    [Fact]
    public async Task ReplacingWithATitleRenamesIt()
    {
        var job = await Finished(await Edit(Fix(title: "Latino", replace: true)));
        Assert.Equal("Show.S01E01.spa.Latino.mka", job.FileName);
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.Latino.mka"], _world.Beside());
    }

    [Fact]
    public async Task ANewFileNeedsATitleOtherThanTheOldName()
    {
        Assert.Equal((400, "bad-edit", "Title"), Refusal(await Edit(Fix(title: null))));
        Assert.Equal((400, "bad-edit", "Title"), Refusal(await Edit(Fix(title: "  "))));
        Assert.Equal((400, "bad-edit", "Title"), Refusal(await Edit(Fix(title: "Latino (fixed)"))));
        Assert.Equal((400, "bad-edit", "Title"), Refusal(await Edit(Fix(title: "../x"))));

        var mka = Path.Combine(_world.Show, "Show.S01E01.spa.Latino.mka");
        File.Move(_world.External, mka);
        _world.Items.Videos[ItemId] = _world.Items.Videos[ItemId] with { AudioStreams = [new AudioStream(2, "spa", "Latino", "aac", 2, true, false, mka)] };
        Assert.Equal((400, "bad-edit", "Title"), Refusal(await Edit(Fix(title: "Latino"))));
        NothingLeft();
        Assert.DoesNotContain(_world.Runner.Runs, r => FakeRunner.Kind(r) == "edit");
    }

    [Fact]
    public async Task EachBadValueNamesItsField()
    {
        Assert.Equal((400, "bad-edit", "OffsetMs"), Refusal(await Edit(new EditInput { OffsetMs = 600_001, Title = "x" })));
        Assert.Equal((400, "bad-edit", "Tempo"), Refusal(await Edit(new EditInput { Tempo = 2.5, Title = "x" })));
        Assert.Equal((400, "bad-edit", "GainDb"), Refusal(await Edit(new EditInput { GainDb = -31, Title = "x" })));
        Assert.Equal((400, "bad-edit", "Cuts"), Refusal(await Edit(new EditInput { Cuts = [new CutInput { StartMs = 5, EndMs = 1 }], Title = "x" })));
        Assert.Equal((400, "bad-edit", "Silences"), Refusal(await Edit(new EditInput { Silences = [new SilenceInput { AtMs = 1, LengthMs = 0 }], Title = "x" })));
        Assert.Equal((400, "bad-edit", null), Refusal(await Edit(null)));
        NothingLeft();
    }

    [Fact]
    public async Task ABodyThatIsntAnEditIsBadEdit()
    {
        var routes = _world.Routes();
        routes.ModelState.AddModelError("input", "not JSON");
        Assert.Equal((400, "bad-edit", null), Refusal(await routes.Edit(ItemId.ToString("N"), "2", new EditInput { Title = "x" })));
    }

    [Fact]
    public async Task CutsAreCheckedAgainstTheTracksOwnLength()
    {
        // ffprobe says the external track lasts 30 s, though the video lasts 60.
        _world.Runner.ProbeJson = """{"streams":[{"codec_name":"aac","channels":2}],"format":{"duration":"30.000"}}""";
        Assert.Equal((400, "bad-edit", "Cuts"), Refusal(await Edit(new EditInput { Title = "x", Cuts = [new CutInput { StartMs = 40_000, EndMs = 45_000 }] })));
        NothingLeft();
    }

    [Fact]
    public async Task WithoutFfprobesAnswerTheVideosLengthIsUsed()
    {
        _world.Runner.ProbeExit = 1;
        Assert.Equal((400, "bad-edit", "Cuts"), Refusal(await Edit(new EditInput { Title = "x", Cuts = [new CutInput { StartMs = 61_000, EndMs = 62_000 }] })));
        var job = await Finished(await Edit(new EditInput { Title = "x", Cuts = [new CutInput { StartMs = 50_000, EndMs = 60_000 }] }));
        Assert.Equal("done", job.State);
        // The probe failed: the encoding is from Jellyfin's listing (AAC, 2 channels).
        var edit = _world.Runner.Last("edit").Arguments.ToList();
        Assert.Equal("aac", edit[edit.IndexOf("-c:a") + 1]);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    [InlineData("5")]
    public async Task OnlyAFileBesideTheVideoIsEdited(string index)
    {
        Assert.Equal((409, "not-external", null), Refusal(await Edit(Fix(), index)));
        NothingLeft();
    }

    [Fact]
    public async Task NoSuchItemOrStreamIsNotFound()
    {
        Assert.Equal((404, "not-found", null), Refusal(await Edit(Fix(), "9")));
        Assert.Equal((404, "not-found", null), Refusal(await Edit(Fix(), "x")));
        Assert.Equal((404, "not-found", null), Refusal(await Edit(Fix(), "2", Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public async Task ANewFileNeverReplacesOneThatIsThere()
    {
        var existing = Path.Combine(_world.Show, "Show.S01E01.spa.Fixed.mka");
        File.WriteAllBytes(existing, [42]);
        Assert.Equal((409, "exists", null), Refusal(await Edit(Fix())));
        // Replacing the edited file doesn't replace a third one either.
        Assert.Equal((409, "exists", null), Refusal(await Edit(Fix(replace: true))));
        Assert.Equal([42], await File.ReadAllBytesAsync(existing));
        NothingLeft();
    }

    [Fact]
    public async Task AFileThatTurnsUpMeanwhileIsntReplacedAndTheJobFails()
    {
        _world.Runner.HoldEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = await Edit(Fix());
        await _world.Runner.EditHalfway.Task.WaitAsync(Wait);
        var appeared = Path.Combine(_world.Show, "Show.S01E01.spa.Fixed.mka");
        File.WriteAllBytes(appeared, [42]);
        _world.Runner.HoldEdit.SetResult();
        var job = await Finished(started);
        Assert.Equal(("failed", "ffmpeg-failed"), (job.State, job.Error));
        Assert.Equal([42], await File.ReadAllBytesAsync(appeared));
        NothingLeft();
    }

    [Fact]
    public async Task AReadOnlyFolderIsReadOnly()
    {
        using (new ReadOnlyFolder(_world.Show, _world.External))
        {
            Assert.Equal((409, "read-only", null), Refusal(await Edit(Fix())));
        }

        NothingLeft();
        Assert.DoesNotContain(_world.Runner.Runs, r => FakeRunner.Kind(r) == "edit");
    }

    [Fact]
    public async Task OneEditAtATimePerItem()
    {
        _world.Runner.HoldEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await Edit(Fix());
        Assert.Equal((409, "busy", null), Refusal(await Edit(Fix(title: "Other"))));
        Assert.Single(_world.Leftovers());
        _world.Runner.HoldEdit.SetResult();
        await Finished(first);
        NothingLeft();
    }

    [Fact]
    public async Task TwoEditsAtATimeOnTheServer()
    {
        _world.Runner.HoldEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = new List<ActionResult<JobStarted>>();
        foreach (var name in new[] { "B", "C" })
        {
            var id = Guid.NewGuid();
            var video = Path.Combine(_world.Show, $"{name}.mkv");
            var track = Path.Combine(_world.Show, $"{name}.spa.mka");
            File.WriteAllBytes(video, [1]);
            File.WriteAllBytes(track, [2]);
            _world.Items.Videos[id] = new VideoItem(id, video, null, [new AudioStream(1, "spa", null, "aac", 2, true, false, track)]);
            others.Add(await Edit(Fix(), "1", id.ToString("N")));
        }

        Assert.Equal(202, Answered(others[0]).Status);
        Assert.Equal(202, Answered(others[1]).Status);
        Assert.Equal((409, "busy", null), Refusal(await Edit(Fix())));
        _world.Runner.HoldEdit.SetResult();
        await Finished(others[0]);
        await Finished(others[1]);
        NothingLeft();
    }

    [Fact]
    public async Task AFailedEditLeavesNothing()
    {
        _world.Runner.EditExit = 1;
        var job = await Finished(await Edit(Fix()));
        Assert.Equal(("failed", "ffmpeg-failed"), (job.State, job.Error));
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.aac"], _world.Beside());
        Assert.Empty(_world.Items.Refreshed);
        NothingLeft();
    }

    [Fact]
    public async Task AnEditThatTakesTooLongTimesOut()
    {
        _world.Runner.EditTimesOut = true;
        var job = await Finished(await Edit(Fix(replace: true)));
        Assert.Equal(("failed", "timeout"), (job.State, job.Error));
        Assert.Equal([4, 5, 6], await File.ReadAllBytesAsync(_world.External));
        NothingLeft();
    }

    [Fact]
    public async Task CancellingAnEditDeletesItsTemporaryFile()
    {
        _world.Runner.HoldEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (_, started) = Answered(await Edit(Fix(replace: true)));
        await _world.Runner.EditHalfway.Task.WaitAsync(Wait);
        Assert.Single(_world.Leftovers());
        Assert.IsType<NoContentResult>(await _world.Routes().CancelJob(started.JobId));
        var job = _world.Jobs.Find(Guid.Parse(started.JobId))!;
        Assert.Equal(("failed", "cancelled"), (job.State, job.Error));
        Assert.Equal(["Show.S01E01.mkv", "Show.S01E01.spa.aac"], _world.Beside());
        NothingLeft();
    }

    [Fact]
    public async Task AnUnknownJobIsNotFound()
    {
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes().Job(Guid.NewGuid().ToString("N"))));
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes().Job("nonsense")));
        Assert.Equal((404, "not-found", null), Refusal(await _world.Routes().CancelJob(Guid.NewGuid().ToString("N"))));
    }
}
