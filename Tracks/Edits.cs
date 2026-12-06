// EchoText — audio tracks beside the video for Jellyfin

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>
/// An edit of an external audio track, as the app sends it
/// (<c>POST /EchoText/Items/{itemId}/Audio/{index}/Edit</c>). Applied in this order: cuts,
/// silences, tempo, offset, gain. Anything left out changes nothing.
/// </summary>
public sealed class EditInput
{
    /// <summary>Gets or sets how far to shift the track, in milliseconds: later when positive, earlier (its start trimmed) when negative.</summary>
    public long OffsetMs { get; set; }

    /// <summary>Gets or sets the tempo factor, pitch kept: 0.95904 (23.976/25) undoes a PAL speed-up.</summary>
    public double Tempo { get; set; } = 1.0;

    /// <summary>Gets or sets the change of volume, in decibels.</summary>
    public double GainDb { get; set; }

    /// <summary>Gets or sets the stretches to remove, in the track's own time.</summary>
    public IReadOnlyList<CutInput>? Cuts { get; set; }

    /// <summary>Gets or sets the silences to insert, at points of the track once cut.</summary>
    public IReadOnlyList<SilenceInput>? Silences { get; set; }

    /// <summary>Gets or sets a value indicating whether the result replaces the edited file; otherwise it is a new file.</summary>
    public bool Replace { get; set; }

    /// <summary>Gets or sets the new file's title (its name's last part). Needed unless <see cref="Replace"/>.</summary>
    public string? Title { get; set; }
}

/// <summary>A stretch to remove, as the app sends it.</summary>
public sealed class CutInput
{
    /// <summary>Gets or sets where it starts, in milliseconds from the track's start.</summary>
    public long StartMs { get; set; }

    /// <summary>Gets or sets where it ends (not included).</summary>
    public long EndMs { get; set; }
}

/// <summary>A silence to insert, as the app sends it.</summary>
public sealed class SilenceInput
{
    /// <summary>Gets or sets where it goes, in milliseconds of the track once cut.</summary>
    public long AtMs { get; set; }

    /// <summary>Gets or sets how long it lasts.</summary>
    public long LengthMs { get; set; }
}

/// <summary>A stretch to remove, checked: inside the track, not overlapping another.</summary>
/// <param name="StartMs">Where it starts.</param>
/// <param name="EndMs">Where it ends (not included).</param>
public sealed record Cut(long StartMs, long EndMs);

/// <summary>A silence to insert, checked.</summary>
/// <param name="AtMs">Where it goes, in the track once cut.</param>
/// <param name="LengthMs">How long it lasts.</param>
public sealed record Silence(long AtMs, long LengthMs);

/// <summary>
/// One stretch of the original track that stays, in the order they are joined, and the silence
/// that follows it.
/// </summary>
/// <param name="StartMs">Where it starts in the original track.</param>
/// <param name="EndMs">Where it ends; null for "to the end of the track".</param>
/// <param name="PadAfterMs">The silence after it, if any.</param>
public sealed record Piece(long StartMs, long? EndMs, long PadAfterMs);

/// <summary>What is kept of the track, in order, and the silence before all of it.</summary>
/// <param name="Pieces">The stretches kept, each with the silence after it.</param>
/// <param name="LeadMs">The silence before the first (one inserted at 0).</param>
public sealed record EditLayout(IReadOnlyList<Piece> Pieces, long LeadMs);

/// <summary>An edit once checked (<see cref="EditRules.Plan"/>): cuts sorted, ends inside the track.</summary>
/// <param name="OffsetMs">The shift, in milliseconds.</param>
/// <param name="Tempo">The tempo factor.</param>
/// <param name="GainDb">The change of volume.</param>
/// <param name="Cuts">The stretches removed, sorted.</param>
/// <param name="Silences">The silences inserted, sorted.</param>
/// <param name="TrackMs">How long the track is, when known.</param>
public sealed record EditPlan(long OffsetMs, double Tempo, double GainDb, IReadOnlyList<Cut> Cuts, IReadOnlyList<Silence> Silences, long? TrackMs)
{
    /// <summary>Gets how long the result will be, when the track's length is known: what progress is measured against.</summary>
    public long? ExpectedMs => TrackMs is { } length
        ? (long)Math.Round((length - Cuts.Sum(c => c.EndMs - c.StartMs) + Silences.Sum(s => s.LengthMs)) / Tempo) + OffsetMs
        : null;

    /// <summary>
    /// The stretches kept once the cuts are out, split where silences go (at their points in the
    /// cut track), each with the silence after it; a silence at 0 goes before everything.
    /// </summary>
    /// <returns>The layout the filter graph joins.</returns>
    public EditLayout Layout()
    {
        var pieces = new List<Piece>();
        long position = 0;
        foreach (var cut in Cuts)
        {
            if (cut.StartMs > position)
            {
                pieces.Add(new Piece(position, cut.StartMs, 0));
            }

            position = Math.Max(position, cut.EndMs);
        }

        if (TrackMs is not { } length || position < length)
        {
            pieces.Add(new Piece(position, null, 0));
        }

        long lead = 0;
        foreach (var silence in Silences)
        {
            if (silence.AtMs == 0)
            {
                lead += silence.LengthMs;
                continue;
            }

            // Walk the pieces in the cut track's time; a point at a piece's end goes after it.
            long start = 0;
            for (var i = 0; i < pieces.Count; i++)
            {
                var piece = pieces[i];
                var end = (piece.EndMs ?? TrackMs) is { } pieceEnd ? start + (pieceEnd - piece.StartMs) : long.MaxValue;
                if (silence.AtMs < end)
                {
                    var at = piece.StartMs + (silence.AtMs - start);
                    pieces[i] = piece with { EndMs = at, PadAfterMs = silence.LengthMs };
                    pieces.Insert(i + 1, new Piece(at, piece.EndMs, piece.PadAfterMs));
                    break;
                }

                if (silence.AtMs == end)
                {
                    pieces[i] = piece with { PadAfterMs = piece.PadAfterMs + silence.LengthMs };
                    break;
                }

                start = end;
            }
        }

        return new EditLayout(pieces, lead);
    }
}

/// <summary>An edit's check: the plan, or the field that is wrong.</summary>
/// <param name="Plan">The plan, when the edit can be made.</param>
/// <param name="BadField">The JSON field that is wrong, when it can't.</param>
public readonly record struct EditCheck(EditPlan? Plan, string? BadField);

/// <summary>
/// The limits of an edit (README.md, "Edits"): offset ±10 minutes, tempo 0.5 to 2, gain ±30 dB,
/// at most 50 cuts and 50 silences, each inside the track and none overlapping another.
/// </summary>
public static class EditRules
{
    /// <summary>The largest shift either way, in milliseconds (10 minutes).</summary>
    public const long MaxOffsetMs = 600_000;

    /// <summary>The slowest tempo.</summary>
    public const double MinTempo = 0.5;

    /// <summary>The fastest tempo.</summary>
    public const double MaxTempo = 2.0;

    /// <summary>The largest change of volume either way, in decibels.</summary>
    public const double MaxGainDb = 30;

    /// <summary>The most cuts in one edit.</summary>
    public const int MaxCuts = 50;

    /// <summary>The most silences in one edit.</summary>
    public const int MaxSilences = 50;

    /// <summary>The longest silence, in milliseconds (10 minutes).</summary>
    public const long MaxSilenceMs = 600_000;

    /// <summary>
    /// How far past the track's end a cut may end, or a silence go, in milliseconds; it is taken
    /// as the end. The app knows the video's length, which can differ a little from the track's.
    /// </summary>
    public const long EndToleranceMs = 2_000;

    /// <summary>The checks that don't need the track: the ranges, the counts, cuts that overlap, silences at one point.</summary>
    /// <param name="input">The edit.</param>
    /// <returns>The JSON field that is wrong, or null.</returns>
    public static string? CheckValues(EditInput input)
    {
        if (input.OffsetMs is < -MaxOffsetMs or > MaxOffsetMs)
        {
            return nameof(EditInput.OffsetMs);
        }

        if (!double.IsFinite(input.Tempo) || input.Tempo < MinTempo || input.Tempo > MaxTempo)
        {
            return nameof(EditInput.Tempo);
        }

        if (!double.IsFinite(input.GainDb) || Math.Abs(input.GainDb) > MaxGainDb)
        {
            return nameof(EditInput.GainDb);
        }

        var cuts = input.Cuts ?? [];
        if (cuts.Count > MaxCuts || cuts.Any(c => c is null || c.StartMs < 0 || c.EndMs <= c.StartMs) || Overlap(cuts))
        {
            return nameof(EditInput.Cuts);
        }

        var silences = input.Silences ?? [];
        if (silences.Count > MaxSilences
            || silences.Any(s => s is null || s.AtMs < 0 || s.LengthMs <= 0 || s.LengthMs > MaxSilenceMs)
            || silences.Select(s => s.AtMs).Distinct().Count() != silences.Count)
        {
            return nameof(EditInput.Silences);
        }

        return null;
    }

    /// <summary>
    /// Checks an edit against the track: cuts start inside it, end by its end (up to
    /// <see cref="EndToleranceMs"/> past it, taken as the end), and leave something; silences go
    /// inside the cut track; the result lasts more than nothing. With the track's length unknown,
    /// only <see cref="CheckValues"/> applies.
    /// </summary>
    /// <param name="input">The edit.</param>
    /// <param name="trackMs">How long the track is, when known.</param>
    /// <returns>The plan, or the field that is wrong.</returns>
    public static EditCheck Plan(EditInput input, long? trackMs)
    {
        if (CheckValues(input) is { } field)
        {
            return new EditCheck(null, field);
        }

        var cuts = (input.Cuts ?? []).Select(c => new Cut(c.StartMs, c.EndMs)).OrderBy(c => c.StartMs).ToList();
        var silences = (input.Silences ?? []).Select(s => new Silence(s.AtMs, s.LengthMs)).OrderBy(s => s.AtMs).ToList();
        if (trackMs is { } length)
        {
            if (cuts.Any(c => c.StartMs >= length || c.EndMs > length + EndToleranceMs))
            {
                return new EditCheck(null, nameof(EditInput.Cuts));
            }

            cuts = cuts.Select(c => c with { EndMs = Math.Min(c.EndMs, length) }).ToList();
            var kept = length - cuts.Sum(c => c.EndMs - c.StartMs);
            if (kept <= 0)
            {
                return new EditCheck(null, nameof(EditInput.Cuts));
            }

            if (silences.Any(s => s.AtMs > kept + EndToleranceMs))
            {
                return new EditCheck(null, nameof(EditInput.Silences));
            }

            silences = silences.Select(s => s with { AtMs = Math.Min(s.AtMs, kept) }).ToList();
            if (silences.Select(s => s.AtMs).Distinct().Count() != silences.Count)
            {
                return new EditCheck(null, nameof(EditInput.Silences));
            }
        }

        var plan = new EditPlan(input.OffsetMs, input.Tempo, input.GainDb, cuts, silences, trackMs);
        return plan.ExpectedMs is <= 0 ? new EditCheck(null, nameof(EditInput.OffsetMs)) : new EditCheck(plan, null);
    }

    private static bool Overlap(IReadOnlyList<CutInput> cuts)
    {
        var sorted = cuts.OrderBy(c => c.StartMs).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].StartMs < sorted[i - 1].EndMs)
            {
                return true;
            }
        }

        return false;
    }
}
