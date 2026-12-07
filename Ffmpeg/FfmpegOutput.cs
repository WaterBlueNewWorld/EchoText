// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>What ffprobe says of a file's first audio stream.</summary>
/// <param name="Codec">Its codec, as FFmpeg names it.</param>
/// <param name="Channels">Its channels.</param>
/// <param name="DurationMs">How long it is, in milliseconds.</param>
public sealed record AudioProbe(string? Codec, int? Channels, long? DurationMs);

/// <summary>What ffprobe says of a file's first video stream, for its keyframes.</summary>
/// <param name="HasVideo">Whether the file has a video stream at all.</param>
/// <param name="FrameRate">Its frame rate (<c>r_frame_rate</c>, worked out); null when unknown.</param>
/// <param name="StartSeconds">When the container's timeline starts (0 when unknown).</param>
/// <param name="DurationMs">How long the file is, in milliseconds (the stream's when the container doesn't say).</param>
public sealed record VideoProbe(bool HasVideo, double? FrameRate, decimal StartSeconds, long? DurationMs);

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
    /// Reads ffprobe's JSON (<see cref="FfmpegArguments.VideoProbe"/>): whether there is a video
    /// stream, its frame rate, and the container's start time and length.
    /// </summary>
    /// <param name="json">What ffprobe wrote.</param>
    /// <returns>What it says, or null when the text isn't ffprobe's.</returns>
    public static VideoProbe? ReadVideoProbe(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var format = root.TryGetProperty("format", out var f) ? f : default;
            var start = Text(format, "start_time") is { } startText && Seconds(startText) is { } seconds ? seconds : 0;
            if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0)
            {
                return new VideoProbe(false, null, start, Milliseconds(format));
            }

            var stream = streams[0];
            return new VideoProbe(true, FrameRate(Text(stream, "r_frame_rate")), start, Milliseconds(format) ?? Milliseconds(stream));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A frame rate as ffprobe writes it, worked out: <c>24000/1001</c> is 23.976…, <c>25/1</c> and
    /// <c>25</c> are 25. <c>0/0</c> (ffprobe doesn't know) and anything else that isn't a rate is null.
    /// </summary>
    /// <param name="text">The rate.</param>
    /// <returns>Frames a second, or null.</returns>
    public static double? FrameRate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        double rate;
        if (slash < 0)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out rate))
            {
                return null;
            }
        }
        else if (double.TryParse(text[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var frames)
            && double.TryParse(text[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds != 0)
        {
            rate = frames / seconds;
        }
        else
        {
            return null;
        }

        return double.IsFinite(rate) && rate > 0 ? rate : null;
    }

    /// <summary>
    /// A time ffprobe writes in seconds (<c>1.400000</c>), exactly; null for <c>N/A</c>, anything that
    /// isn't one, or one too far from 0 to be a video's (a trillion seconds or more either way).
    /// </summary>
    /// <param name="text">The time.</param>
    /// <returns>The seconds, or null.</returns>
    public static decimal? Seconds(string? text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && Math.Abs(seconds) < 1_000_000_000_000m
            ? seconds
            : null;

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

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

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
