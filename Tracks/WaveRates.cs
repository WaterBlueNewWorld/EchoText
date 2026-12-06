// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>The sample rates a track's sound is given at (<c>GET …/Audio/{index}/Wave?rate=</c>): enough for a picture of it.</summary>
public static class WaveRates
{
    /// <summary>The rate when none is asked for.</summary>
    public const int Default = 8000;

    /// <summary>Gets the rates that may be asked for.</summary>
    public static IReadOnlyList<int> Allowed { get; } = [8000, 11025, 16000, 22050];

    /// <summary>The rate asked for: <see cref="Default"/> when none is, null when it isn't one of <see cref="Allowed"/>.</summary>
    /// <param name="text">The <c>rate</c> query parameter, as it came.</param>
    /// <returns>The rate, or null.</returns>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Default;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var rate) && Allowed.Contains(rate) ? rate : null;
    }
}
