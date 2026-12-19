// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Ffmpeg;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>What Jellyfin's ffprobe and FFmpeg are run with, the encodings, and reading what they write.</summary>
public sealed class FfmpegArgumentsTests
{
    [Fact]
    public void AnUploadIsCopiedIntoMatroskaNeverReEncoded() =>
        Assert.Equal(
            [
                "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
                "-protocol_whitelist", "file", "-i", "file:/data/uploads/a.upload",
                "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
                "-c", "copy",
                "-metadata:s:a:0", "language=spa", "-metadata:s:a:0", "title=Latino",
                "-f", "matroska", "file:/media/tv/.echotext-1.tmp",
            ],
            FfmpegArguments.Remux("/data/uploads/a.upload", "/media/tv/.echotext-1.tmp", "spa", "Latino"));

    [Fact]
    public void WithoutATitleOnlyTheLanguageIsTagged() =>
        Assert.Equal(
            ["-metadata:s:a:0", "language=eng", "-f", "matroska", "file:/o"],
            FfmpegArguments.Remux("/i", "/o", "eng", null).TakeLast(5));

    [Fact]
    public void AnEditGoesThroughItsGraphWithProgressOnStandardOutput() =>
        Assert.Equal(
            [
                "-hide_banner", "-nostdin", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y",
                "-protocol_whitelist", "file", "-i", "file:/media/tv/Show.spa.mka",
                "-filter_complex", "[0:a:0]volume=2dB[out]",
                "-map", "[out]", "-map_metadata", "-1", "-map_chapters", "-1",
                "-c:a", "ac3", "-b:a", "640k", "-ac", "6",
                "-metadata:s:a:0", "language=spa", "-metadata:s:a:0", "title=Latino fixed",
                "-f", "matroska", "file:/media/tv/.echotext-2.tmp",
            ],
            FfmpegArguments.Edit("/media/tv/Show.spa.mka", "/media/tv/.echotext-2.tmp", "[0:a:0]volume=2dB[out]", AudioEncoding.For("ac3", 6), "spa", "Latino fixed"));

    [Fact]
    public void ALosslessEditHasNoBitRateAndUnknownChannelsAreKept()
    {
        var arguments = FfmpegArguments.Edit("/i", "/o", "[0:a:0]anull[out]", AudioEncoding.For("flac", null), "und", null);
        Assert.Contains("flac", arguments);
        Assert.DoesNotContain("-b:a", arguments);
        Assert.DoesNotContain("-ac", arguments);
    }

    [Fact]
    public void ProbingAsksForTheFirstAudioStreamAsJson() =>
        Assert.Equal(
            ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name,channels,duration:format=duration", "-of", "json", "-protocol_whitelist", "file", "file:/media/a b;c.mka"],
            FfmpegArguments.Probe("/media/a b;c.mka"));

    [Theory]
    [InlineData("aac", 2, "aac", 192, 2)]
    [InlineData("AAC", 6, "aac", 576, 6)]
    [InlineData("ac3", 2, "ac3", 256, 2)]
    [InlineData("ac3", 6, "ac3", 640, 6)]
    [InlineData("eac3", 6, "eac3", 640, 6)]
    [InlineData("opus", 2, "libopus", 128, 2)]
    [InlineData("opus", 8, "libopus", 512, 8)]
    [InlineData("mp3", 2, "aac", 192, 2)]
    [InlineData("dts", 6, "aac", 576, 6)]
    [InlineData("truehd", 8, "aac", 768, 8)]
    [InlineData("vorbis", 1, "aac", 96, 1)]
    public void TheOriginalsCodecWhenFfmpegCanElseAac(string codec, int channels, string encoder, int bitrate, int expectedChannels) =>
        Assert.Equal(new AudioEncoding(encoder, bitrate, expectedChannels), AudioEncoding.For(codec, channels));

    [Fact]
    public void MoreChannelsThanTheEncoderTakesIsAac()
    {
        Assert.Equal(new AudioEncoding("aac", 768, 8), AudioEncoding.For("eac3", 8));
        Assert.Equal(new AudioEncoding("aac", 768, 8), AudioEncoding.For("ac3", 8));
    }

    [Fact]
    public void FlacStaysLosslessAndNothingKnownIsStereoAac()
    {
        Assert.Equal(new AudioEncoding("flac", null, 2), AudioEncoding.For("flac", 2));
        Assert.Equal(new AudioEncoding("aac", 192, null), AudioEncoding.For(null, null));
        Assert.Equal(new AudioEncoding("aac", 192, null), AudioEncoding.For("pcm_s16le", 0));
    }

    [Fact]
    public void ProbeJsonGivesCodecChannelsAndLength()
    {
        const string Json = """
            {
                "programs": [],
                "streams": [{ "codec_name": "eac3", "channels": 6, "duration": "100.000000" }],
                "format": { "duration": "1325.418000" }
            }
            """;
        Assert.Equal(new AudioProbe("eac3", 6, 1_325_418), FfmpegOutput.ReadProbe(Json));
    }

    [Fact]
    public void WithoutTheFilesLengthTheStreamsIsUsed() =>
        Assert.Equal(new AudioProbe("aac", 2, 12_345), FfmpegOutput.ReadProbe("""{"streams":[{"codec_name":"aac","channels":2,"duration":"12.3456"}],"format":{}}"""));

    [Theory]
    [InlineData("""{"streams":[],"format":{"duration":"1.0"}}""")]
    [InlineData("""{"format":{"duration":"1.0"}}""")]
    [InlineData("not json")]
    [InlineData("")]
    public void NoAudioStreamIsNothing(string json) => Assert.Null(FfmpegOutput.ReadProbe(json));

    [Fact]
    public void AnUnknownLengthIsNull() =>
        Assert.Equal(new AudioProbe("aac", null, null), FfmpegOutput.ReadProbe("""{"streams":[{"codec_name":"aac","duration":"N/A"}],"format":{"duration":"N/A"}}"""));

    [Theory]
    [InlineData("out_time_us=1500000", 1_500_000L)]
    [InlineData("out_time_ms=1500000", 1_500_000L)]
    [InlineData("out_time_us=N/A", null)]
    [InlineData("out_time=00:00:01.500000", null)]
    [InlineData("progress=continue", null)]
    [InlineData("total_size=1234", null)]
    [InlineData("nonsense", null)]
    [InlineData("out_time_us=-5", null)]
    public void ProgressIsReadFromOutTime(string line, long? microseconds) =>
        Assert.Equal(microseconds, FfmpegOutput.ProgressMicroseconds(line));

    [Fact]
    public void TheFractionIsOfTheExpectedLengthBetweenZeroAndOne()
    {
        Assert.Equal(0.42, FfmpegOutput.Fraction(42_000_000, 100_000), 6);
        Assert.Equal(1, FfmpegOutput.Fraction(200_000_000, 100_000));
        Assert.Equal(0, FfmpegOutput.Fraction(5, 0));
    }
}
