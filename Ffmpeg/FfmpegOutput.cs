// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>What ffprobe says of a file's first audio stream.</summary>
/// <param name="Codec">Its codec, as FFmpeg names it.</param>
/// <param name="Channels">Its channels.</param>
/// <param name="DurationMs">How long it is, in milliseconds.</param>
public sealed record AudioProbe(string? Codec, int? Channels, long? DurationMs);

/// <summary>Reading what Jellyfin's ffprobe and FFmpeg write: ffprobe's JSON, FFmpeg's progress lines.</summary>
public static class FfmpegOutput
{
    /// <summary>
    /// Reads ffprobe's JSON (<see cref="FfmpegArguments.Probe"/>): the first audio stream's codec and
    /// channels, and the file's length (the stream's when the file has none).
    /// </summary>
    /// <param name="json">What ffprobe wrote.</param>
    /// <returns>The stream, or null when there is no audio stream or the text isn't ffprobe's.</returns>
    public static AudioProbe? ReadProbe(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0)
            {
                return null;
            }

            var stream = streams[0];
            var codec = stream.TryGetProperty("codec_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
            int? channels = stream.TryGetProperty("channels", out var count) && count.TryGetInt32(out var c) && c > 0 ? c : null;
            var duration = Milliseconds(root.TryGetProperty("format", out var format) ? format : default)
                ?? Milliseconds(stream);
            return new AudioProbe(codec, channels, duration);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// How far the output is, from one of <c>-progress</c>'s lines: <c>out_time_us</c>, or
    /// <c>out_time_ms</c> (which FFmpeg also writes in microseconds).
    /// </summary>
    /// <param name="line">A line FFmpeg wrote on standard output.</param>
    /// <returns>Microseconds of output, or null for any other line.</returns>
    public static long? ProgressMicroseconds(string line)
    {
        var equals = line.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
        {
            return null;
        }

        var key = line[..equals].Trim();
        if (key is not ("out_time_us" or "out_time_ms"))
        {
            return null;
        }

        return long.TryParse(line[(equals + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;
    }

    /// <summary>How much of the work is done, from 0 to 1: <paramref name="microseconds"/> of <paramref name="expectedMs"/>.</summary>
    /// <param name="microseconds">The output so far.</param>
    /// <param name="expectedMs">How long the output will be.</param>
    /// <returns>The fraction.</returns>
    public static double Fraction(long microseconds, long expectedMs) =>
        expectedMs <= 0 ? 0 : Math.Clamp(microseconds / (expectedMs * 1000.0), 0, 1);

    private static long? Milliseconds(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("duration", out var duration))
        {
            return null;
        }

        var text = duration.ValueKind == JsonValueKind.String ? duration.GetString() : duration.ValueKind == JsonValueKind.Number ? duration.GetRawText() : null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds > 0
            ? (long)Math.Floor(seconds * 1000)
            : null;
    }
}
