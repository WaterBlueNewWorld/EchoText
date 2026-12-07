// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Ffmpeg;

namespace Jellyfin.Plugin.EchoText.Keyframes;

/// <summary>One packet's line from ffprobe (<see cref="FfmpegArguments.Packets"/>).</summary>
/// <param name="Seconds">When it is shown (its <c>pts_time</c>), in seconds, exactly as ffprobe wrote it.</param>
/// <param name="IsKeyframe">Whether it is a keyframe (a <c>K</c> in its flags).</param>
public readonly record struct Packet(decimal Seconds, bool IsKeyframe);

/// <summary>
/// A video's keyframes, from ffprobe's packet lines as they come: each keyframe's time in whole
/// milliseconds from the start of the file's timeline (the container's start time taken off, then
/// rounded down; one before the start counts as 0), and how far the scan is. One thread adds the
/// lines (ffprobe's output) while others may ask how far it is; the keyframes are read once ffprobe
/// is done.
/// </summary>
public sealed class KeyframeCollector
{
    private readonly decimal _startSeconds;
    private readonly long? _durationMs;
    private readonly HashSet<long> _keyframes = [];
    private long _lastMs;

    /// <summary>Creates it for one scan.</summary>
    /// <param name="startSeconds">When the container's timeline starts (ffprobe's <c>start_time</c>).</param>
    /// <param name="durationMs">How long the file is, for the progress; null when unknown.</param>
    public KeyframeCollector(decimal startSeconds, long? durationMs)
    {
        _startSeconds = startSeconds;
        _durationMs = durationMs;
    }

    /// <summary>
    /// Gets how far the scan is, from 0 to 0.99 (1 is for a scan that is done): the latest packet's
    /// time so far against the file's length; 0 when its length is unknown.
    /// </summary>
    public double Progress =>
        _durationMs is > 0 and var duration
            ? Math.Round(Math.Clamp(Interlocked.Read(ref _lastMs) / (double)duration, 0, 0.99), 3)
            : 0;

    /// <summary>
    /// Reads one of ffprobe's lines, <c>pts_time,flags</c>. A line without a time (<c>N/A</c>), or that
    /// isn't a packet's, is skipped.
    /// </summary>
    /// <param name="line">The line.</param>
    public void Add(string line)
    {
        if (ReadPacket(line) is not { } packet)
        {
            return;
        }

        var ms = MillisecondsOf(packet.Seconds, _startSeconds);
        if (ms > Interlocked.Read(ref _lastMs))
        {
            Interlocked.Exchange(ref _lastMs, ms);
        }

        if (packet.IsKeyframe)
        {
            _keyframes.Add(ms);
        }
    }

    /// <summary>The keyframes read, in milliseconds, ascending, each once.</summary>
    /// <returns>Their times.</returns>
    public long[] Keyframes() => _keyframes.Order().ToArray();

    /// <summary>One packet's line: <c>0.041708,K__</c> is a keyframe at 0.041708 s; <c>N/A,K__</c> has no time.</summary>
    /// <param name="line">The line.</param>
    /// <returns>The packet, or null when the line has no time or isn't a packet's.</returns>
    public static Packet? ReadPacket(string line)
    {
        var fields = line.Split(',');
        if (fields.Length < 2 || FfmpegOutput.Seconds(fields[0].Trim()) is not { } seconds)
        {
            return null;
        }

        return new Packet(seconds, fields[1].Contains('K', StringComparison.Ordinal));
    }

    /// <summary>
    /// A time on the file's own timeline, in whole milliseconds: <paramref name="seconds"/> less the
    /// container's start, rounded down (so a line snapped to it starts on the keyframe, never a frame
    /// late); a time before the start is 0.
    /// </summary>
    /// <param name="seconds">A packet's time.</param>
    /// <param name="startSeconds">When the container's timeline starts.</param>
    /// <returns>Milliseconds from the start.</returns>
    public static long MillisecondsOf(decimal seconds, decimal startSeconds)
    {
        // FfmpegOutput.Seconds keeps both below a trillion seconds, so this fits a long.
        var ms = decimal.Floor((seconds - startSeconds) * 1000);
        return ms <= 0 ? 0 : (long)ms;
    }
}
