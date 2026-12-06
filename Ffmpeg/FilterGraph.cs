// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;
using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>
/// An edit as an FFmpeg filter graph (<c>-filter_complex</c>), from the input's first audio stream
/// to <c>[out]</c>, in the contract's order: cuts (the stretches kept, <c>atrim</c>, joined with
/// <c>concat</c>), silences (<c>apad</c> after the stretch before each one, <c>adelay</c> for one at
/// the start: silence in the track's own format), tempo (<c>atempo</c>, chained within 0.5 to 2),
/// offset (<c>adelay</c> later, <c>atrim</c> earlier), gain (<c>volume</c>). Every number is one
/// EchoText formats, in the invariant culture; nothing from a request goes in as text.
/// </summary>
public static class FilterGraph
{
    /// <summary>The stream every edit reads: the input's first audio stream.</summary>
    public const string Input = "[0:a:0]";

    /// <summary>The label of the graph's output.</summary>
    public const string Output = "[out]";

    /// <summary>The filter graph for <paramref name="plan"/>.</summary>
    /// <param name="plan">A checked edit.</param>
    /// <returns>The value of <c>-filter_complex</c>.</returns>
    public static string Build(EditPlan plan)
    {
        var layout = plan.Layout();
        var pieces = layout.Pieces;
        var chains = new List<string>();
        string joined;
        if (pieces.Count == 1)
        {
            var filters = PieceFilters(pieces[0], layout.LeadMs);
            if (filters.Count == 0)
            {
                joined = Input;
            }
            else
            {
                chains.Add(Input + string.Join(',', filters) + "[cat]");
                joined = "[cat]";
            }
        }
        else
        {
            var count = pieces.Count;
            chains.Add(Input + "asplit=" + Number(count) + string.Concat(Enumerable.Range(0, count).Select(i => $"[a{Number(i)}]")));
            for (var i = 0; i < count; i++)
            {
                var filters = PieceFilters(pieces[i], i == 0 ? layout.LeadMs : 0);
                chains.Add($"[a{Number(i)}]" + (filters.Count == 0 ? "anull" : string.Join(',', filters)) + $"[p{Number(i)}]");
            }

            chains.Add(string.Concat(Enumerable.Range(0, count).Select(i => $"[p{Number(i)}]")) + $"concat=n={Number(count)}:v=0:a=1[cat]");
            joined = "[cat]";
        }

        var tail = TailFilters(plan);
        chains.Add(joined + (tail.Count == 0 ? "anull" : string.Join(',', tail)) + Output);
        return string.Join(';', chains);
    }

    /// <summary>
    /// <c>atempo</c> filters that together change the tempo by <paramref name="factor"/>, each within
    /// 0.5 to 2 (what older FFmpegs take in one); none for 1.
    /// </summary>
    /// <param name="factor">The tempo factor (above 0).</param>
    /// <returns>The filters, in order.</returns>
    public static IReadOnlyList<string> Atempo(double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "A tempo factor is above 0.");
        }

        var filters = new List<string>();
        var left = factor;
        while (left > EditRules.MaxTempo)
        {
            filters.Add("atempo=2");
            left /= 2;
        }

        while (left < EditRules.MinTempo)
        {
            filters.Add("atempo=0.5");
            left /= 0.5;
        }

        if (Math.Abs(left - 1) > 1e-9)
        {
            filters.Add("atempo=" + left.ToString("0.######", CultureInfo.InvariantCulture));
        }

        return filters;
    }

    /// <summary>Milliseconds as seconds with three decimals, as FFmpeg's durations take them: 1200 is "1.200".</summary>
    /// <param name="milliseconds">The time.</param>
    /// <returns>The text.</returns>
    public static string Seconds(long milliseconds) =>
        (milliseconds / 1000m).ToString("0.000", CultureInfo.InvariantCulture);

    private static List<string> PieceFilters(Piece piece, long leadMs)
    {
        var filters = new List<string>();
        if (piece.StartMs > 0 || piece.EndMs is not null)
        {
            var bounds = new List<string>();
            if (piece.StartMs > 0)
            {
                bounds.Add("start=" + Seconds(piece.StartMs));
            }

            if (piece.EndMs is { } end)
            {
                bounds.Add("end=" + Seconds(end));
            }

            filters.Add("atrim=" + string.Join(':', bounds));
            filters.Add("asetpts=PTS-STARTPTS");
        }

        if (leadMs > 0)
        {
            filters.Add("adelay=delays=" + Number(leadMs) + ":all=1");
        }

        if (piece.PadAfterMs > 0)
        {
            filters.Add("apad=pad_dur=" + Seconds(piece.PadAfterMs));
        }

        return filters;
    }

    private static List<string> TailFilters(EditPlan plan)
    {
        var filters = new List<string>(Atempo(plan.Tempo));
        if (plan.OffsetMs > 0)
        {
            filters.Add("adelay=delays=" + Number(plan.OffsetMs) + ":all=1");
        }
        else if (plan.OffsetMs < 0)
        {
            filters.Add("atrim=start=" + Seconds(-plan.OffsetMs));
            filters.Add("asetpts=PTS-STARTPTS");
        }

        if (plan.GainDb != 0)
        {
            filters.Add("volume=" + plan.GainDb.ToString("0.##", CultureInfo.InvariantCulture) + "dB");
        }

        return filters;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
