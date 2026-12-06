// EchoText — audio tracks beside the video for Jellyfin

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>
/// How an edited track is encoded: in the original's codec when FFmpeg can encode it (AAC, AC-3,
/// E-AC-3, Opus, FLAC), else AAC; with the same number of channels.
/// </summary>
/// <param name="Encoder">FFmpeg's encoder (<c>-c:a</c>).</param>
/// <param name="BitrateKbps">The bit rate (<c>-b:a</c>), in kb/s; null for a lossless one.</param>
/// <param name="Channels">The channels (<c>-ac</c>); null when not known (FFmpeg keeps the input's).</param>
public sealed record AudioEncoding(string Encoder, int? BitrateKbps, int? Channels)
{
    /// <summary>The most channels FFmpeg's AC-3 and E-AC-3 encoders take (5.1).</summary>
    public const int MaxDolbyChannels = 6;

    /// <summary>The most channels Opus is encoded with here (7.1).</summary>
    public const int MaxOpusChannels = 8;

    /// <summary>The encoding for a track in <paramref name="codec"/> with <paramref name="channels"/> channels.</summary>
    /// <param name="codec">The original's codec, as FFmpeg names it (Jellyfin lists the same names).</param>
    /// <param name="channels">The original's channels, when known.</param>
    /// <returns>The encoding.</returns>
    public static AudioEncoding For(string? codec, int? channels)
    {
        var count = channels is > 0 ? channels : null;
        return codec?.ToLowerInvariant() switch
        {
            "aac" => Aac(count),
            "ac3" when count is null or <= MaxDolbyChannels => new AudioEncoding("ac3", Dolby(count), count),
            "eac3" when count is null or <= MaxDolbyChannels => new AudioEncoding("eac3", Dolby(count), count),
            "opus" when count is null or <= MaxOpusChannels => new AudioEncoding("libopus", 64 * (count ?? 2), count),
            "flac" => new AudioEncoding("flac", null, count),
            _ => Aac(count),
        };
    }

    // 96 kb/s a channel: 192 for stereo, 576 for 5.1.
    private static AudioEncoding Aac(int? channels) => new("aac", 96 * (channels ?? 2), channels);

    // 128 kb/s a channel, at most 640 (AC-3's highest): 256 for stereo, 640 for 5.1.
    private static int Dolby(int? channels) => Math.Min(128 * (channels ?? 2), 640);
}
