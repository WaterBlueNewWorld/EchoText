// EchoText — audio tracks beside the video for Jellyfin

using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Keyframes;
using Jellyfin.Plugin.EchoText.Tracks;
using Microsoft.AspNetCore.Mvc;
using static Jellyfin.Plugin.EchoText.Tests.World;
using Refusals = Jellyfin.Plugin.EchoText.Tracks.Refusal;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>
/// A video's keyframes: ffprobe's lines and frame rates, the scans (shared, one at a time), the
/// cache and when it is read again, failures remembered for ten minutes, and the route's answers.
/// </summary>
public sealed class KeyframesTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    private KeyframeReply Ask(Guid? item = null, string? mediaSourceId = null, Guid? who = null) =>
        _world.KeyframeService.Find(item ?? ItemId, mediaSourceId, who ?? Member);

    /// <summary>Asks, lets the scan it starts end, and asks again.</summary>
    private async Task<KeyframeReply> Scanned(Guid? item = null, string? mediaSourceId = null)
    {
        var first = Ask(item, mediaSourceId);
        Assert.Equal(0, first.Progress);
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        return Ask(item, mediaSourceId);
    }

    private static void AssertKeyframes(KeyframeReply reply, long[] keyframes)
    {
        Assert.Null(reply.Refusal);
        Assert.Null(reply.Progress);
        Assert.Equal(keyframes, reply.Keyframes!.Keyframes);
    }

    private static void AssertRefused(KeyframeReply reply, Refusals refusal)
    {
        Assert.Equal(refusal, reply.Refusal);
        Assert.Null(reply.Keyframes);
        Assert.Null(reply.Progress);
    }

    // ffprobe's lines

    [Theory]
    [InlineData("0.000000,K__", "0", true)]
    [InlineData("0.041708,___", "0.041708", false)]
    [InlineData("1420.044000,K_D", "1420.044", true)]
    [InlineData("-0.080000,K__", "-0.08", true)]
    [InlineData(" 2.5 ,__", "2.5", false)]
    public void APacketsLineIsItsTimeAndWhetherItIsAKeyframe(string line, string seconds, bool keyframe) =>
        Assert.Equal(new Packet(decimal.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture), keyframe), KeyframeCollector.ReadPacket(line));

    [Theory]
    [InlineData("N/A,K__")]
    [InlineData("N/A,___")]
    [InlineData("")]
    [InlineData("0.000000")]
    [InlineData("packet,K__")]
    [InlineData("1e40,K__")]
    public void ALineWithoutATimeIsSkipped(string line) => Assert.Null(KeyframeCollector.ReadPacket(line));

    [Fact]
    public void KeyframesAreMillisecondsFromTheStartOfTheFilesTimelineSortedAndOnce()
    {
        // A .ts that starts at 1.4 s: its first keyframe is at 0.
        var collector = new KeyframeCollector(1.4m, 10_000);
        foreach (var line in new[]
        {
            "1.400000,K__",
            "1.441708,___",
            "5.402000,K__",
            "N/A,K__",
            "3.402000,K__",
            "3.402000,K__",
            "3.402999,K__",
            "1.399000,K__",
            "4.000000,___",
        })
        {
            collector.Add(line);
        }

        Assert.Equal([0, 2002, 4002], collector.Keyframes());
    }

    [Theory]
    [InlineData("0.041708", "0", 41)]
    [InlineData("2.002000", "0", 2002)]
    [InlineData("2.0029999", "0", 2002)]
    [InlineData("1.400000", "1.4", 0)]
    [InlineData("1.399000", "1.4", 0)]
    [InlineData("3601.5", "-0.5", 3602000)]
    public void TimesAreRoundedDown(string seconds, string start, long ms) =>
        Assert.Equal(ms, KeyframeCollector.MillisecondsOf(Dec(seconds), Dec(start)));

    [Fact]
    public void ProgressIsTheLatestPacketAgainstTheLength()
    {
        var collector = new KeyframeCollector(0, 60_000);
        Assert.Equal(0, collector.Progress);
        collector.Add("30.000000,___");
        Assert.Equal(0.5, collector.Progress);
        collector.Add("29.958292,___");
        Assert.Equal(0.5, collector.Progress);
        collector.Add("60.000000,K__");
        Assert.Equal(0.99, collector.Progress);
        Assert.Equal(0, new KeyframeCollector(0, null).Progress);
    }

    [Theory]
    [InlineData("24000/1001", 24000.0 / 1001)]
    [InlineData("30000/1001", 30000.0 / 1001)]
    [InlineData("25/1", 25.0)]
    [InlineData("25", 25.0)]
    [InlineData("50/2", 25.0)]
    [InlineData("0/0", null)]
    [InlineData("1/0", null)]
    [InlineData("0/1", null)]
    [InlineData("-25/1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("N/A", null)]
    [InlineData("25/x", null)]
    public void TheFrameRateIsTheFractionWorkedOut(string? text, double? rate) => Assert.Equal(rate, FfmpegOutput.FrameRate(text));

    [Fact]
    public void TheVideoProbeGivesTheFrameRateStartAndLength()
    {
        Assert.Equal(
            new VideoProbe(true, 24000.0 / 1001, 1.4m, 1_420_044),
            FfmpegOutput.ReadVideoProbe("""{"programs":[],"streams":[{"r_frame_rate":"24000/1001","duration":"1400.000000"}],"format":{"start_time":"1.400000","duration":"1420.044000"}}"""));
        // No container length: the stream's. No start time: 0. No frame rate known: null.
        Assert.Equal(
            new VideoProbe(true, null, 0, 1_400_000),
            FfmpegOutput.ReadVideoProbe("""{"streams":[{"r_frame_rate":"0/0","duration":"1400.000000"}],"format":{"start_time":"N/A"}}"""));
        // No video stream.
        Assert.Equal(
            new VideoProbe(false, null, 0, 180_000),
            FfmpegOutput.ReadVideoProbe("""{"programs":[],"streams":[],"format":{"start_time":"0.000000","duration":"180.000000"}}"""));
        Assert.Null(FfmpegOutput.ReadVideoProbe("Invalid data found when processing input"));
    }

    [Fact]
    public void FfprobesArgumentsAreTheFirstVideoStreams()
    {
        Assert.Equal(
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=r_frame_rate,duration:format=start_time,duration", "-of", "json", "-protocol_whitelist", "file", "file:/media/Film/Film.ts"],
            FfmpegArguments.VideoProbe("/media/Film/Film.ts"));
        Assert.Equal(
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", "-protocol_whitelist", "file", "file:/media/Film/Film.ts"],
            FfmpegArguments.Packets("/media/Film/Film.ts"));
    }

    // The scans

    [Fact]
    public async Task TheFirstRequestStartsTheScanAndALaterOneHasTheKeyframes()
    {
        var reply = await Scanned();
        AssertKeyframes(reply, [0, 2002]);
        Assert.Equal(24000.0 / 1001, reply.Keyframes!.FrameRate);
        Assert.Equal(60_000, reply.Keyframes.DurationMs);

        var video = _world.Runner.Last("video");
        Assert.Equal(FakePaths.Ffprobe, video.FileName);
        Assert.Equal(FfmpegArguments.VideoProbe(_world.Video), video.Arguments);
        Assert.Equal(TimeSpan.FromMinutes(1), video.Timeout);
        var packets = _world.Runner.Last("packets");
        Assert.Equal(FakePaths.Ffprobe, packets.FileName);
        Assert.Equal(FfmpegArguments.Packets(_world.Video), packets.Arguments);
        Assert.Equal(TimeSpan.FromMinutes(15), packets.Timeout);
    }

    [Fact]
    public async Task TheContainersStartTimeIsTakenOff()
    {
        _world.Runner.VideoJson = """{"streams":[{"r_frame_rate":"25/1"}],"format":{"start_time":"1.400000","duration":"10.000000"}}""";
        _world.Runner.PacketLines = ["1.400000,K__", "1.440000,___", "3.400000,K__", "3.440000,___"];
        var reply = await Scanned();
        AssertKeyframes(reply, [0, 2000]);
        Assert.Equal(25.0, reply.Keyframes!.FrameRate);
        Assert.Equal(10_000, reply.Keyframes.DurationMs);
    }

    [Fact]
    public async Task TwoRequestsShareOneScan()
    {
        _world.Runner.HoldPackets = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(0, Ask().Progress);
        await _world.Runner.PacketsRunning.Task.WaitAsync(Wait);

        // Halfway: the last packet so far is at 30 s of 60.
        Assert.Equal(0.5, Ask().Progress);
        Assert.Equal(0.5, Ask(who: Admin).Progress);
        Assert.Equal(1, _world.Runner.Count("video"));
        Assert.Equal(1, _world.Runner.Count("packets"));

        _world.Runner.HoldPackets.SetResult();
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        AssertKeyframes(Ask(), [0, 2002]);
        AssertKeyframes(Ask(who: Admin), [0, 2002]);
        Assert.Equal(1, _world.Runner.Count("packets"));
    }

    [Fact]
    public async Task OneScanRunsAtATimeOnTheServerAndTheOthersWait()
    {
        var other = Guid.NewGuid();
        var otherVideo = Path.Combine(_world.Show, "Show.S01E02.mkv");
        File.WriteAllBytes(otherVideo, [1, 2, 3, 4]);
        _world.Items.Videos[other] = new VideoItem(other, otherVideo, null, []);

        _world.Runner.HoldPackets = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(0, Ask().Progress);
        await _world.Runner.PacketsRunning.Task.WaitAsync(Wait);
        Assert.Equal(0, Ask(other).Progress);

        // The second waits its turn: not even its first ffprobe runs.
        await Task.Delay(300);
        Assert.Equal(1, _world.Runner.Count("video"));
        Assert.Equal(1, _world.Runner.Count("packets"));
        Assert.Equal(0, Ask(other).Progress);

        _world.Runner.HoldPackets.SetResult();
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        AssertKeyframes(Ask(), [0, 2002]);
        AssertKeyframes(Ask(other), [0, 2002]);
        Assert.Equal(2, _world.Runner.Count("packets"));
        Assert.Equal(1, _world.Runner.MostPacketsAtOnce);
        Assert.Equal(otherVideo, _world.Runner.Last("packets").Arguments[^1]["file:".Length..]);
    }

    [Fact]
    public async Task PastFourScansRunningOrWaitingANewOneIsBusyUntilOneEnds()
    {
        // The security review before 0.2.0: a user could ask for every file in the libraries.
        var others = new List<Guid>();
        for (var i = 2; i <= 6; i++)
        {
            var other = Guid.NewGuid();
            var path = Path.Combine(_world.Show, $"Show.S01E0{i}.mkv");
            File.WriteAllBytes(path, [1, 2, 3, (byte)i]);
            _world.Items.Videos[other] = new VideoItem(other, path, null, []);
            others.Add(other);
        }

        _world.Runner.HoldPackets = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(0, Ask().Progress);
        await _world.Runner.PacketsRunning.Task.WaitAsync(Wait);
        Assert.Equal(4, KeyframeStore.MaxScans);
        Assert.Equal(0, Ask(others[0]).Progress);
        Assert.Equal(0, Ask(others[1]).Progress);
        Assert.Equal(0, Ask(others[2]).Progress);
        AssertRefused(Ask(others[3]), Refusals.Busy);
        // One already running or waiting still answers with its progress.
        Assert.Equal(0, Ask(others[2]).Progress);

        _world.Runner.HoldPackets.SetResult();
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        Assert.Equal(0, Ask(others[3]).Progress);
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        AssertKeyframes(Ask(others[3]), [0, 2002]);
    }

    [Fact]
    public async Task AFileWithoutAVideoStreamIsNotVideo()
    {
        _world.Runner.VideoJson = """{"programs":[],"streams":[],"format":{"start_time":"0.000000","duration":"180.000000"}}""";
        AssertRefused(await Scanned(), Refusals.NotVideo);
        Assert.Equal(0, _world.Runner.Count("packets"));

        // Kept like keyframes: not asked of ffprobe again, even after a restart.
        _world.Restart();
        AssertRefused(Ask(), Refusals.NotVideo);
        Assert.Equal(1, _world.Runner.Count("video"));
    }

    // The cache

    [Fact]
    public async Task TheKeyframesAreKeptOnDiskForTheFileAsItWas()
    {
        AssertKeyframes(await Scanned(), [0, 2002]);
        var file = Path.Combine(_world.KeyframeFolder, ItemId.ToString("N") + ".json");
        using (var json = JsonDocument.Parse(File.ReadAllText(file)))
        {
            var entry = json.RootElement;
            Assert.Equal(KeyframeCache.FormatVersion, entry.GetProperty("Format").GetInt32());
            Assert.Equal(_world.Video, entry.GetProperty("Path").GetString());
            Assert.Equal(3, entry.GetProperty("Size").GetInt64());
            Assert.Equal(new FileInfo(_world.Video).LastWriteTimeUtc, entry.GetProperty("Modified").GetDateTime().ToUniversalTime());
            Assert.Equal([0, 2002], entry.GetProperty("Keyframes").EnumerateArray().Select(k => k.GetInt64()));
        }

        Assert.Empty(Directory.GetFiles(_world.KeyframeFolder, "*.tmp"));

        // After a restart, from the disk: no ffprobe.
        _world.Restart();
        var reply = Ask();
        AssertKeyframes(reply, [0, 2002]);
        Assert.Equal(24000.0 / 1001, reply.Keyframes!.FrameRate);
        Assert.Equal(60_000, reply.Keyframes.DurationMs);
        Assert.Equal(1, _world.Runner.Count("packets"));
    }

    [Fact]
    public async Task AFileOfAnotherSizeIsScannedAgain()
    {
        AssertKeyframes(await Scanned(), [0, 2002]);
        var modified = File.GetLastWriteTimeUtc(_world.Video);
        File.WriteAllBytes(_world.Video, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(_world.Video, modified);
        _world.Runner.PacketLines = ["0.000000,K__", "5.000000,K__"];

        AssertKeyframes(await Scanned(), [0, 5000]);
        Assert.Equal(2, _world.Runner.Count("packets"));
        _world.Restart();
        AssertKeyframes(Ask(), [0, 5000]);
        Assert.Equal(2, _world.Runner.Count("packets"));
    }

    [Fact]
    public async Task AFileChangedSinceIsScannedAgain()
    {
        AssertKeyframes(await Scanned(), [0, 2002]);
        File.SetLastWriteTimeUtc(_world.Video, File.GetLastWriteTimeUtc(_world.Video).AddMinutes(1));
        _world.Runner.PacketLines = ["0.000000,K__", "5.000000,K__"];

        // In memory and on disk alike.
        _world.Restart();
        AssertKeyframes(await Scanned(), [0, 5000]);
        Assert.Equal(2, _world.Runner.Count("packets"));
    }

    [Fact]
    public async Task ACacheFileThatCantBeReadOrIsOfAnotherFormatIsScannedAgain()
    {
        AssertKeyframes(await Scanned(), [0, 2002]);
        var file = Path.Combine(_world.KeyframeFolder, ItemId.ToString("N") + ".json");
        var stamp = FileStamp.Of(_world.Video)!.Value;
        File.WriteAllText(file, JsonSerializer.Serialize(KeyframeEntry.For(_world.Video, stamp) with { Format = KeyframeCache.FormatVersion + 1, Keyframes = [7] }));
        _world.Restart();
        AssertKeyframes(await Scanned(), [0, 2002]);

        File.WriteAllText(file, "{not json");
        _world.Restart();
        AssertKeyframes(await Scanned(), [0, 2002]);
        Assert.Equal(3, _world.Runner.Count("packets"));
    }

    [Fact]
    public void AnEntryIsForOneFileAsItWas()
    {
        var stamp = new FileStamp(3, new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
        var entry = KeyframeEntry.For(_world.Video, stamp);
        Assert.True(entry.IsFor(_world.Video, stamp));
        Assert.False(entry.IsFor(_world.Video, stamp with { Size = 4 }));
        Assert.False(entry.IsFor(_world.Video, stamp with { ModifiedUtc = stamp.ModifiedUtc.AddTicks(1) }));
        Assert.False(entry.IsFor(_world.External, stamp));
        Assert.False((entry with { Format = 0 }).IsFor(_world.Video, stamp));
        Assert.False((entry with { Path = "Show.S01E01.mkv" }).IsFor(_world.Video, stamp));
    }

    // Failures

    [Fact]
    public async Task AFailedScanIsRememberedTenMinutesThenTriedAgain()
    {
        _world.Runner.PacketsExit = 1;
        AssertRefused(await Scanned(), Refusals.KeyframesFailed);
        Assert.Equal(1, _world.Runner.Count("packets"));

        _world.Clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        AssertRefused(Ask(), Refusals.KeyframesFailed);
        Assert.Equal(1, _world.Runner.Count("packets"));

        _world.Runner.PacketsExit = 0;
        _world.Clock.Advance(TimeSpan.FromSeconds(1));
        AssertKeyframes(await Scanned(), [0, 2002]);
        Assert.Equal(2, _world.Runner.Count("packets"));
        Assert.True(File.Exists(Path.Combine(_world.KeyframeFolder, ItemId.ToString("N") + ".json")));
    }

    [Fact]
    public async Task AFailureIsNeverKeptOnDisk()
    {
        _world.Runner.PacketsExit = 1;
        AssertRefused(await Scanned(), Refusals.KeyframesFailed);
        Assert.False(File.Exists(Path.Combine(_world.KeyframeFolder, ItemId.ToString("N") + ".json")));
    }

    [Fact]
    public async Task AScanOverItsTimeIsAFailure()
    {
        _world.Runner.PacketsTimeOut = true;
        AssertRefused(await Scanned(), Refusals.KeyframesFailed);
    }

    [Fact]
    public async Task AFailedVideoProbeIsAFailureAndReadsNoPackets()
    {
        _world.Runner.VideoExit = 1;
        AssertRefused(await Scanned(), Refusals.KeyframesFailed);
        Assert.Equal(0, _world.Runner.Count("packets"));
    }

    [Fact]
    public async Task AFileChangedAfterAFailureIsTriedAgainAtOnce()
    {
        _world.Runner.PacketsExit = 1;
        AssertRefused(await Scanned(), Refusals.KeyframesFailed);
        _world.Runner.PacketsExit = 0;
        File.WriteAllBytes(_world.Video, [1, 2, 3, 4, 5]);
        AssertKeyframes(await Scanned(), [0, 2002]);
    }

    [Fact]
    public async Task StoppingTheServerStopsTheScanAndRemembersNothing()
    {
        _world.Runner.HoldPackets = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(0, Ask().Progress);
        await _world.Runner.PacketsRunning.Task.WaitAsync(Wait);
        await _world.KeyframeStore.StopAsync().WaitAsync(Wait);
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        Assert.False(Directory.Exists(_world.KeyframeFolder) && Directory.EnumerateFileSystemEntries(_world.KeyframeFolder).Any());

        // Not a failure: still being read, as far as the app can tell, until the server is gone.
        Assert.Equal(0, Ask().Progress);
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        Assert.Equal(0, Ask().Progress);
        Assert.Equal(1, _world.Runner.Count("packets"));

        // A new start scans it.
        _world.Runner.HoldPackets = null;
        _world.Restart();
        AssertKeyframes(await Scanned(), [0, 2002]);
    }

    // What the item is

    [Fact]
    public void AnItemTheUserCantSeeIsNotFound()
    {
        _world.Items.Hidden.Add((ItemId, Member));
        AssertRefused(Ask(), Refusals.NotFound);
        AssertRefused(Ask(Guid.NewGuid()), Refusals.NotFound);
        AssertRefused(Ask(Guid.Empty), Refusals.NotFound);
        AssertRefused(Ask(who: Guid.Empty), Refusals.NotFound);
        Assert.Empty(_world.Runner.Runs);
    }

    [Fact]
    public void AnItemThatIsntAVideoIsNotVideo()
    {
        var song = Guid.NewGuid();
        _world.Items.Others[song] = new UserVideo(song, false, null);
        AssertRefused(Ask(song), Refusals.NotVideo);
        Assert.Empty(_world.Runner.Runs);
    }

    [Fact]
    public void AVideoThatIsntAPlainLocalFileIsNotFile()
    {
        // A .strm link, a disc folder: Jellyfin gives no file.
        var link = Guid.NewGuid();
        _world.Items.Others[link] = new UserVideo(link, true, null);
        AssertRefused(Ask(link), Refusals.NotFile);

        // Outside every library.
        var outside = Guid.NewGuid();
        _world.Items.Others[outside] = new UserVideo(outside, true, _world.Outside);
        AssertRefused(Ask(outside), Refusals.NotFile);

        // Not there any more.
        var gone = Guid.NewGuid();
        _world.Items.Others[gone] = new UserVideo(gone, true, Path.Combine(_world.Show, "Show.S01E09.mkv"));
        AssertRefused(Ask(gone), Refusals.NotFile);

        // A folder, not a file.
        var folder = Guid.NewGuid();
        _world.Items.Others[folder] = new UserVideo(folder, true, Path.Combine(_world.Show, "extras"));
        AssertRefused(Ask(folder), Refusals.NotFile);

        Assert.Empty(_world.Runner.Runs);
    }

    [Fact]
    public async Task AnotherVersionIsReadFromItsOwnFileAndKeptUnderItsOwnId()
    {
        var version = Guid.NewGuid();
        var versionFile = Path.Combine(_world.Show, "Show.S01E01 - 720p.mkv");
        File.WriteAllBytes(versionFile, [9, 9]);
        _world.Items.Videos[version] = new VideoItem(version, versionFile, null, []);
        _world.Items.Versions[(ItemId, version.ToString("N"))] = version;

        AssertKeyframes(await Scanned(mediaSourceId: version.ToString("N")), [0, 2002]);
        Assert.Equal(FfmpegArguments.Packets(versionFile), _world.Runner.Last("packets").Arguments);
        Assert.True(File.Exists(Path.Combine(_world.KeyframeFolder, version.ToString("N") + ".json")));

        // The item's own id is its own file.
        AssertKeyframes(await Scanned(mediaSourceId: ItemId.ToString("N")), [0, 2002]);
        Assert.Equal(FfmpegArguments.Packets(_world.Video), _world.Runner.Last("packets").Arguments);

        // A source the item doesn't have is not found.
        AssertRefused(Ask(mediaSourceId: Guid.NewGuid().ToString("N")), Refusals.NotFound);
        AssertRefused(Ask(mediaSourceId: "not-an-id"), Refusals.NotFound);
    }

    // The route

    [Fact]
    public async Task TheRouteAnswers202WithRetryAfterThen200()
    {
        var routes = _world.Routes(Member);
        var first = await routes.Keyframes(ItemId.ToString("N"), null);
        var accepted = Assert.IsAssignableFrom<ObjectResult>(first.Result);
        Assert.Equal(202, accepted.StatusCode);
        Assert.Equal(new ScanProgress(0), accepted.Value);
        Assert.Equal("2", routes.HttpContext.Response.Headers.RetryAfter.ToString());

        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        var (status, answer) = Answered(await _world.Routes(Member).Keyframes(ItemId.ToString("N"), ItemId.ToString("N")));
        Assert.Equal(200, status);
        Assert.Equal([0, 2002], answer.Keyframes);
        Assert.Equal(24000.0 / 1001, answer.FrameRate);
        Assert.Equal(60_000, answer.DurationMs);
    }

    [Fact]
    public async Task TheRoutesRefusalsAre422()
    {
        _world.Runner.PacketsExit = 1;
        await _world.Routes(Member).Keyframes(ItemId.ToString("N"), null);
        await _world.KeyframeStore.ScansEnded().WaitAsync(Wait);
        Assert.Equal((422, "keyframes-failed", null), Refusal(await _world.Routes(Member).Keyframes(ItemId.ToString("N"), null)));

        var link = Guid.NewGuid();
        _world.Items.Others[link] = new UserVideo(link, true, null);
        Assert.Equal((422, "not-file", null), Refusal(await _world.Routes(Member).Keyframes(link.ToString("N"), null)));

        var song = Guid.NewGuid();
        _world.Items.Others[song] = new UserVideo(song, false, null);
        Assert.Equal((422, "not-video", null), Refusal(await _world.Routes(Member).Keyframes(song.ToString("N"), null)));
    }

    [Fact]
    public void TheAnswersJsonAlwaysHasFrameRateAndDuration()
    {
        // Jellyfin leaves nulls out of its answers; these two are always there.
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        Assert.Equal(
            """{"Keyframes":[0,2002],"FrameRate":null,"DurationMs":null}""",
            JsonSerializer.Serialize(new KeyframesAnswer([0, 2002], null, null), options));
        Assert.Equal(
            """{"Keyframes":[],"FrameRate":25,"DurationMs":60000}""",
            JsonSerializer.Serialize(new KeyframesAnswer([], 25, 60_000), options));
        Assert.Equal("""{"Progress":0.5}""", JsonSerializer.Serialize(new ScanProgress(0.5), options));
    }

    private static decimal Dec(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}
