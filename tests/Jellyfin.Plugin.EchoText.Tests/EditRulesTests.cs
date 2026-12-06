// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>The limits of an edit, and which field each refusal names.</summary>
public sealed class EditRulesTests
{
    private const long Minute = 60_000;

    private static string? Bad(EditInput input, long? trackMs = Minute) => EditRules.Plan(input, trackMs).BadField;

    private static EditPlan Good(EditInput input, long? trackMs = Minute)
    {
        var check = EditRules.Plan(input, trackMs);
        Assert.Null(check.BadField);
        return check.Plan!;
    }

    private static CutInput Cut(long start, long end) => new() { StartMs = start, EndMs = end };

    private static SilenceInput Silence(long at, long length) => new() { AtMs = at, LengthMs = length };

    [Fact]
    public void AnEmptyEditChangesNothing()
    {
        var plan = Good(new EditInput());
        Assert.Equal((0L, 1.0, 0.0), (plan.OffsetMs, plan.Tempo, plan.GainDb));
        Assert.Empty(plan.Cuts);
        Assert.Empty(plan.Silences);
        Assert.Equal(Minute, plan.ExpectedMs);
    }

    [Theory]
    [InlineData(-600_000, null)]
    [InlineData(600_000, null)]
    [InlineData(-600_001, "OffsetMs")]
    [InlineData(600_001, "OffsetMs")]
    public void TheOffsetIsTenMinutesEitherWay(long offset, string? field) =>
        Assert.Equal(field, EditRules.CheckValues(new EditInput { OffsetMs = offset }));

    [Theory]
    [InlineData(0.5, null)]
    [InlineData(2.0, null)]
    [InlineData(0.95904, null)]
    [InlineData(0.4999, "Tempo")]
    [InlineData(2.0001, "Tempo")]
    [InlineData(0, "Tempo")]
    [InlineData(-1, "Tempo")]
    [InlineData(double.NaN, "Tempo")]
    [InlineData(double.PositiveInfinity, "Tempo")]
    public void TheTempoIsHalfToDouble(double tempo, string? field) =>
        Assert.Equal(field, EditRules.CheckValues(new EditInput { Tempo = tempo }));

    [Theory]
    [InlineData(-30, null)]
    [InlineData(30, null)]
    [InlineData(-30.01, "GainDb")]
    [InlineData(30.01, "GainDb")]
    [InlineData(double.NaN, "GainDb")]
    [InlineData(double.NegativeInfinity, "GainDb")]
    public void TheGainIsThirtyDecibelsEitherWay(double gain, string? field) =>
        Assert.Equal(field, EditRules.CheckValues(new EditInput { GainDb = gain }));

    [Fact]
    public void FiftyCutsAndNoMore()
    {
        var fifty = Enumerable.Range(0, 50).Select(i => Cut(i * 1000, (i * 1000) + 500)).ToList();
        Assert.Null(Bad(new EditInput { Cuts = fifty }));
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [.. fifty, Cut(55_000, 55_500)] }));
    }

    [Fact]
    public void FiftySilencesAndNoMore()
    {
        var fifty = Enumerable.Range(0, 50).Select(i => Silence(i * 1000, 100)).ToList();
        Assert.Null(Bad(new EditInput { Silences = fifty }));
        Assert.Equal("Silences", Bad(new EditInput { Silences = [.. fifty, Silence(55_000, 100)] }));
    }

    [Fact]
    public void CutsMayTouchButNotOverlap()
    {
        Assert.Null(Bad(new EditInput { Cuts = [Cut(0, 5000), Cut(5000, 8000)] }));
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(0, 5000), Cut(4999, 8000)] }));
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(10_000, 20_000), Cut(12_000, 13_000)] }));
    }

    [Fact]
    public void CutsComeInAnyOrderAndAreSorted()
    {
        var plan = Good(new EditInput { Cuts = [Cut(30_000, 31_000), Cut(0, 1000), Cut(10_000, 12_000)] });
        Assert.Equal([new Cut(0, 1000), new Cut(10_000, 12_000), new Cut(30_000, 31_000)], plan.Cuts);
    }

    [Theory]
    [InlineData(-1, 1000)]
    [InlineData(1000, 1000)]
    [InlineData(2000, 1000)]
    public void ACutRunsForward(long start, long end) => Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(start, end)] }));

    [Fact]
    public void ACutStartsInsideTheTrack()
    {
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(Minute, Minute + 100)] }));
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(Minute + 500, Minute + 1000)] }));
    }

    [Fact]
    public void ACutEndsByTheEndOrALittlePastItWhichIsTheEnd()
    {
        var plan = Good(new EditInput { Cuts = [Cut(50_000, Minute + EditRules.EndToleranceMs)] });
        Assert.Equal(new Cut(50_000, Minute), plan.Cuts.Single());
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(50_000, Minute + EditRules.EndToleranceMs + 1)] }));
    }

    [Fact]
    public void CuttingEverythingLeavesNothingToEdit()
    {
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(0, Minute)] }));
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(0, 30_000), Cut(30_000, Minute + 1)] }));
    }

    [Fact]
    public void ASilenceLastsUpToTenMinutes()
    {
        Assert.Null(Bad(new EditInput { Silences = [Silence(0, EditRules.MaxSilenceMs)] }));
        Assert.Equal("Silences", Bad(new EditInput { Silences = [Silence(0, EditRules.MaxSilenceMs + 1)] }));
        Assert.Equal("Silences", Bad(new EditInput { Silences = [Silence(0, 0)] }));
        Assert.Equal("Silences", Bad(new EditInput { Silences = [Silence(-1, 100)] }));
    }

    [Fact]
    public void TwoSilencesNeverGoAtOnePoint()
    {
        Assert.Equal("Silences", Bad(new EditInput { Silences = [Silence(1000, 100), Silence(1000, 200)] }));
        // Points past the end are the end: two of them would be at one point.
        Assert.Equal("Silences", Bad(new EditInput { Silences = [Silence(Minute + 1, 100), Silence(Minute + 2, 100)] }));
    }

    [Fact]
    public void SilencesGoInsideTheCutTrack()
    {
        // The cut track lasts 50 s.
        var cuts = new List<CutInput> { Cut(0, 10_000) };
        var plan = Good(new EditInput { Cuts = cuts, Silences = [Silence(50_000 + EditRules.EndToleranceMs, 300)] });
        Assert.Equal(new Silence(50_000, 300), plan.Silences.Single());
        Assert.Equal("Silences", Bad(new EditInput { Cuts = cuts, Silences = [Silence(50_000 + EditRules.EndToleranceMs + 1, 300)] }));
    }

    [Fact]
    public void AnOffsetThatTrimsEverythingIsRefused()
    {
        Assert.Equal("OffsetMs", Bad(new EditInput { OffsetMs = -Minute }, Minute));
        Assert.Null(Bad(new EditInput { OffsetMs = -(Minute - 1) }, Minute));
        // At double the tempo, the track lasts 30 s.
        Assert.Equal("OffsetMs", Bad(new EditInput { OffsetMs = -30_000, Tempo = 2 }, Minute));
    }

    [Fact]
    public void WithoutTheTracksLengthOnlyTheValuesAreChecked()
    {
        var plan = Good(new EditInput { Cuts = [Cut(Minute * 5, Minute * 6)], Silences = [Silence(Minute * 9, 100)] }, null);
        Assert.Null(plan.ExpectedMs);
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [Cut(5, 1)] }, null));
    }

    [Fact]
    public void MissingEntriesAreRefused()
    {
        Assert.Equal("Cuts", Bad(new EditInput { Cuts = [null!] }));
        Assert.Equal("Silences", Bad(new EditInput { Silences = [null!] }));
    }

    [Fact]
    public void TheResultsLengthCountsEveryStep()
    {
        // 60 s, 10 s cut, 800 ms of silence, slowed to 0.5, 1.2 s later.
        var plan = Good(new EditInput { Cuts = [Cut(10_000, 20_000)], Silences = [Silence(30_000, 800)], Tempo = 0.5, OffsetMs = 1200 });
        Assert.Equal(((60_000 - 10_000 + 800) * 2) + 1200, plan.ExpectedMs);
    }
}
