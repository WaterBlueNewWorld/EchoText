// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Tracks;
using Microsoft.AspNetCore.Mvc;
using static Jellyfin.Plugin.EchoText.Tests.World;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>A track's sound as a WAV: the rates, which file and stream, FFmpeg's arguments, the answer and its refusals.</summary>
public sealed class WaveTests : IDisposable
{
    private readonly World _world = new();

    public void Dispose() => _world.Dispose();

    private async Task<(IActionResult Result, EchoTextController Routes)> Wave(string index, string? rate = null, string? item = null)
    {
        var routes = _world.Routes();
        return (await routes.Wave(item ?? ItemId.ToString("N"), index, rate), routes);
    }

    private static byte[] Sent(EchoTextController routes) => ((MemoryStream)routes.HttpContext.Response.Body).ToArray();

    [Theory]
    [InlineData(null, 8000)]
    [InlineData("", 8000)]
    [InlineData("8000", 8000)]
    [InlineData("11025", 11025)]
    [InlineData("16000", 16000)]
    [InlineData("22050", 22050)]
    [InlineData("44100", null)]
    [InlineData("48000", null)]
    [InlineData("7999", null)]
    [InlineData("-8000", null)]
    [InlineData("+8000", null)]
    [InlineData("8000.0", null)]
    [InlineData(" 8000", null)]
    [InlineData("eight", null)]
    public void OnlyFourRates(string? text, int? rate) => Assert.Equal(rate, WaveRates.Parse(text));

    [Fact]
    public void TheArgumentsGiveMono16BitPcmOnStandardOutput() =>
        Assert.Equal(
            [
                "-hide_banner", "-nostdin", "-loglevel", "error",
                "-protocol_whitelist", "file", "-i", "file:/media/Film/Film.mkv",
                "-map", "0:a:1",
                "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
                "-ac", "1", "-ar", "11025", "-c:a", "pcm_s16le",
                "-fflags", "+bitexact", "-f", "wav", "pipe:1",
            ],
            FfmpegArguments.Wave("/media/Film/Film.mkv", 1, 11025));

    [Fact]
    public void AnEmbeddedTrackIsReadFromTheVideoAsItsNthAudioStream()
    {
        var video = _world.Items.Videos[ItemId];
        Assert.Equal(new WaveSource(_world.Video, 0), AudioService.WaveSourceOf(video, video.AudioStreams[0], _world.Items.Roots));
        // Index 4 is the second embedded audio stream, whatever external ones Jellyfin lists between.
        Assert.Equal(new WaveSource(_world.Video, 1), AudioService.WaveSourceOf(video, video.AudioStreams[3], _world.Items.Roots));
    }

    [Fact]
    public void ExternalTracksComeBeforeEmbeddedOnesAsJellyfinMayListThem()
    {
        // Jellyfin 12.1 lists an external .mka as index 0, the video as 1 and the embedded audio as 2.
        var external = Path.Combine(_world.Show, "Show.S01E01.spa.mka");
        File.WriteAllBytes(external, [1]);
        var video = new VideoItem(ItemId, _world.Video, null,
        [
            new AudioStream(0, "spa", null, "aac", 2, true, false, external),
            new AudioStream(2, "eng", null, "aac", 2, false, true, null),
        ]);
        Assert.Equal(new WaveSource(external, 0), AudioService.WaveSourceOf(video, video.AudioStreams[0], _world.Items.Roots));
        Assert.Equal(new WaveSource(_world.Video, 0), AudioService.WaveSourceOf(video, video.AudioStreams[1], _world.Items.Roots));
    }

    [Fact]
    public void AnExternalTrackIsReadFromItsFileInsideALibrary()
    {
        var video = _world.Items.Videos[ItemId];
        Assert.Equal(new WaveSource(_world.External, 0), AudioService.WaveSourceOf(video, video.AudioStreams[1], _world.Items.Roots));
        // Below the video's folder, still in the library: read, never written.
        Assert.Equal(new WaveSource(_world.Nested, 0), AudioService.WaveSourceOf(video, video.AudioStreams[2], _world.Items.Roots));
        // Outside every library: never read.
        Assert.Null(AudioService.WaveSourceOf(video, video.AudioStreams[4], _world.Items.Roots));
    }

    [Fact]
    public void TwoStreamsInOneExternalFileAreItsFirstAndSecond()
    {
        var video = new VideoItem(ItemId, _world.Video, null,
        [
            new AudioStream(1, "eng", null, "aac", 2, false, true, null),
            new AudioStream(2, "spa", null, "aac", 2, true, false, _world.External),
            new AudioStream(3, "spa", null, "ac3", 6, true, false, _world.External),
        ]);
        Assert.Equal(new WaveSource(_world.External, 1), AudioService.WaveSourceOf(video, video.AudioStreams[2], _world.Items.Roots));
    }

    [Fact]
    public async Task TheWaveIsSentAsFfmpegWritesIt()
    {
        var (result, routes) = await Wave("2", "16000");
        Assert.IsType<EmptyResult>(result);
        Assert.Equal(200, routes.HttpContext.Response.StatusCode);
        Assert.Equal("audio/wav", routes.HttpContext.Response.ContentType);
        Assert.Equal([(byte)'R', (byte)'I', (byte)'F', (byte)'F', 1, 2, 3, 4], Sent(routes));
        var run = _world.Runner.Last("wave");
        Assert.Equal(FakePaths.Ffmpeg, run.FileName);
        Assert.Equal(FfmpegArguments.Wave(_world.External, 0, 16000), run.Arguments);
        Assert.Equal(TimeSpan.FromMinutes(30), run.Timeout);
    }

    [Fact]
    public async Task AnEmbeddedTracksWaveReadsTheVideo()
    {
        await Wave("4");
        Assert.Equal(FfmpegArguments.Wave(_world.Video, 1, 8000), _world.Runner.Last("wave").Arguments);
    }

    [Theory]
    [InlineData("44100")]
    [InlineData("abc")]
    public async Task AnotherRateIsBadRate(string rate)
    {
        Assert.Equal((400, "bad-rate", null), Refusal((await Wave("2", rate)).Result));
        Assert.Empty(_world.Runner.Runs);
    }

    [Theory]
    [InlineData("9")]
    [InlineData("x")]
    [InlineData("5")]
    public async Task NoSuchStreamOrOneOutsideTheLibrariesIsNotFound(string index)
    {
        Assert.Equal((404, "not-found", null), Refusal((await Wave(index)).Result));
        Assert.Empty(_world.Runner.Runs);
    }

    [Fact]
    public async Task NoSuchItemIsNotFound() =>
        Assert.Equal((404, "not-found", null), Refusal((await Wave("2", item: Guid.NewGuid().ToString("N"))).Result));

    [Fact]
    public async Task FfmpegFailingBeforeWritingIsNotAudio()
    {
        _world.Runner.WaveExit = 1;
        var (result, routes) = await Wave("2");
        Assert.Equal((422, "not-audio", null), Refusal(result));
        Assert.Empty(Sent(routes));
    }

    [Fact]
    public async Task FfmpegFailingMidwayBreaksTheAnswerOff()
    {
        _world.Runner.WaveFailsMidway = true;
        var target = new Target();
        Assert.Null(await _world.Audio.StreamWaveAsync(ItemId, 2, 8000, target, CancellationToken.None));
        Assert.Equal((1, 4, true), (target.Begun, target.Bytes, target.Broken));
    }

    [Fact]
    public async Task AWaveThatEndsWellIsntBrokenOff()
    {
        var target = new Target();
        Assert.Null(await _world.Audio.StreamWaveAsync(ItemId, 2, 8000, target, CancellationToken.None));
        Assert.Equal((1, 8, false), (target.Begun, target.Bytes, target.Broken));
    }

    [Fact]
    public async Task AClientGoneBeforeAnyBytesIsNoRefusal()
    {
        var target = new Target();
        Assert.Null(await _world.Audio.StreamWaveAsync(ItemId, 2, 8000, target, new CancellationToken(true)));
        Assert.Equal((0, false), (target.Begun, target.Broken));
    }

    [Fact]
    public async Task OnlyAdministrators()
    {
        var routes = _world.Routes(Member);
        Assert.Equal((403, "not-admin", null), Refusal(await routes.Wave(ItemId.ToString("N"), "2", null)));
        routes = _world.Routes(apiKey: true);
        Assert.Equal((403, "not-admin", null), Refusal(await routes.Wave(ItemId.ToString("N"), "2", null)));
        Assert.Empty(_world.Runner.Runs);
    }

    private sealed class Target : IWaveTarget
    {
        public int Begun { get; private set; }

        public int Bytes { get; private set; }

        public bool Broken { get; private set; }

        public void Begin() => Begun++;

        public Task WriteAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken)
        {
            Bytes += chunk.Length;
            return Task.CompletedTask;
        }

        public void Break() => Broken = true;
    }
}
