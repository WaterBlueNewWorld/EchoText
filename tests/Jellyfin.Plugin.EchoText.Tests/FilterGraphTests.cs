// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>The edit as an FFmpeg filter graph: exact graphs, in the contract's order.</summary>
public sealed class FilterGraphTests
{
    private const long Minute = 60_000;

    private static EditPlan Plan(long offset = 0, double tempo = 1, double gain = 0, Cut[]? cuts = null, Silence[]? silences = null, long? track = Minute) =>
        new(offset, tempo, gain, cuts ?? [], silences ?? [], track);

    [Fact]
    public void NoChangeIsANullFilter() => Assert.Equal("[0:a:0]anull[out]", FilterGraph.Build(Plan()));

    [Fact]
    public void GainIsVolume() => Assert.Equal("[0:a:0]volume=-3.5dB[out]", FilterGraph.Build(Plan(gain: -3.5)));

    [Fact]
    public void APositiveOffsetDelays() => Assert.Equal("[0:a:0]adelay=delays=1500:all=1[out]", FilterGraph.Build(Plan(offset: 1500)));

    [Fact]
    public void ANegativeOffsetTrimsTheStart() =>
        Assert.Equal("[0:a:0]atrim=start=1.200,asetpts=PTS-STARTPTS[out]", FilterGraph.Build(Plan(offset: -1200)));

    [Fact]
    public void TempoThenOffsetThenGain() =>
        Assert.Equal(
            "[0:a:0]atempo=0.95904,atrim=start=1.200,asetpts=PTS-STARTPTS,volume=2dB[out]",
            FilterGraph.Build(Plan(offset: -1200, tempo: 0.95904, gain: 2)));

    [Fact]
    public void ACutAtTheStartKeepsTheRest() =>
        Assert.Equal(
            "[0:a:0]atrim=start=5.000,asetpts=PTS-STARTPTS[cat];[cat]anull[out]",
            FilterGraph.Build(Plan(cuts: [new Cut(0, 5000)])));

    [Fact]
    public void ACutToTheEndKeepsTheStart() =>
        Assert.Equal(
            "[0:a:0]atrim=end=50.000,asetpts=PTS-STARTPTS[cat];[cat]anull[out]",
            FilterGraph.Build(Plan(cuts: [new Cut(50_000, Minute)])));

    [Fact]
    public void ACutInTheMiddleJoinsTwoStretches() =>
        Assert.Equal(
            "[0:a:0]asplit=2[a0][a1];[a0]atrim=end=10.000,asetpts=PTS-STARTPTS[p0];[a1]atrim=start=20.000,asetpts=PTS-STARTPTS[p1];[p0][p1]concat=n=2:v=0:a=1[cat];[cat]anull[out]",
            FilterGraph.Build(Plan(cuts: [new Cut(10_000, 20_000)])));

    [Fact]
    public void ASilenceSplitsAStretchAtItsPointInTheCutTrack()
    {
        // 30 s into the cut track is 40 s into the original: 10 s of it were cut before.
        var plan = Plan(cuts: [new Cut(10_000, 20_000)], silences: [new Silence(30_000, 800)]);
        Assert.Equal(
            "[0:a:0]asplit=3[a0][a1][a2];"
            + "[a0]atrim=end=10.000,asetpts=PTS-STARTPTS[p0];"
            + "[a1]atrim=start=20.000:end=40.000,asetpts=PTS-STARTPTS,apad=pad_dur=0.800[p1];"
            + "[a2]atrim=start=40.000,asetpts=PTS-STARTPTS[p2];"
            + "[p0][p1][p2]concat=n=3:v=0:a=1[cat];[cat]anull[out]",
            FilterGraph.Build(plan));
        Assert.Equal(Minute - 10_000 + 800, plan.ExpectedMs);
    }

    [Fact]
    public void ASilenceWhereACutWasGoesBetweenTheStretches() =>
        Assert.Equal(
            "[0:a:0]asplit=2[a0][a1];[a0]atrim=end=10.000,asetpts=PTS-STARTPTS,apad=pad_dur=0.300[p0];[a1]atrim=start=20.000,asetpts=PTS-STARTPTS[p1];[p0][p1]concat=n=2:v=0:a=1[cat];[cat]anull[out]",
            FilterGraph.Build(Plan(cuts: [new Cut(10_000, 20_000)], silences: [new Silence(10_000, 300)])));

    [Fact]
    public void SilencesAtTheStartAndTheEnd() =>
        Assert.Equal(
            "[0:a:0]adelay=delays=1000:all=1,apad=pad_dur=0.500[cat];[cat]anull[out]",
            FilterGraph.Build(Plan(silences: [new Silence(0, 1000), new Silence(Minute, 500)])));

    [Fact]
    public void EveryStepInOrderCutsSilencesTempoOffsetGain()
    {
        var plan = Plan(offset: 250, tempo: 1.25, gain: -6, cuts: [new Cut(0, 2000)], silences: [new Silence(5000, 1000)]);
        Assert.Equal(
            "[0:a:0]asplit=2[a0][a1];"
            + "[a0]atrim=start=2.000:end=7.000,asetpts=PTS-STARTPTS,apad=pad_dur=1.000[p0];"
            + "[a1]atrim=start=7.000,asetpts=PTS-STARTPTS[p1];"
            + "[p0][p1]concat=n=2:v=0:a=1[cat];"
            + "[cat]atempo=1.25,adelay=delays=250:all=1,volume=-6dB[out]",
            FilterGraph.Build(plan));
    }

    [Fact]
    public void WithoutTheTracksLengthTheLastStretchRunsToTheEnd()
    {
        var plan = Plan(cuts: [new Cut(0, 1000)], silences: [new Silence(500_000, 100)], track: null);
        Assert.Equal(
            "[0:a:0]asplit=2[a0][a1];[a0]atrim=start=1.000:end=501.000,asetpts=PTS-STARTPTS,apad=pad_dur=0.100[p0];[a1]atrim=start=501.000,asetpts=PTS-STARTPTS[p1];[p0][p1]concat=n=2:v=0:a=1[cat];[cat]anull[out]",
            FilterGraph.Build(plan));
    }

    [Fact]
    public void NumbersAreWrittenTheSameInEveryCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(
                "[0:a:0]atempo=0.95904,atrim=start=1.200,asetpts=PTS-STARTPTS,volume=-1.5dB[out]",
                FilterGraph.Build(Plan(offset: -1200, tempo: 0.95904, gain: -1.5)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData(1.0, new string[0])]
    [InlineData(0.95904, new[] { "atempo=0.95904" })]
    [InlineData(2.0, new[] { "atempo=2" })]
    [InlineData(0.5, new[] { "atempo=0.5" })]
    [InlineData(3.0, new[] { "atempo=2", "atempo=1.5" })]
    [InlineData(4.0, new[] { "atempo=2", "atempo=2" })]
    [InlineData(0.25, new[] { "atempo=0.5", "atempo=0.5" })]
    [InlineData(0.3, new[] { "atempo=0.5", "atempo=0.6" })]
    public void TempoIsChainedWithinHalfToDouble(double factor, string[] filters) => Assert.Equal(filters, FilterGraph.Atempo(factor));

    [Fact]
    public void ATempoOfNothingIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FilterGraph.Atempo(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FilterGraph.Atempo(double.NaN));
    }

    [Theory]
    [InlineData(0, "0.000")]
    [InlineData(1200, "1.200")]
    [InlineData(5, "0.005")]
    [InlineData(3_600_000, "3600.000")]
    public void MillisecondsAsSeconds(long milliseconds, string seconds) => Assert.Equal(seconds, FilterGraph.Seconds(milliseconds));
}
