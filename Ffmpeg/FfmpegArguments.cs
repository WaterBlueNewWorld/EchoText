// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>
/// The argument lists EchoText runs Jellyfin's ffprobe and FFmpeg with. They are lists, passed to
/// the process one by one (never through a shell). Paths go in as <c>file:</c> URLs, so a folder
/// named like one of FFmpeg's protocols is still a folder. Outputs are always Matroska
/// (<c>-f matroska</c>), whatever the name of the temporary file they go to.
/// </summary>
public static class FfmpegArguments
{
    /// <summary>
    /// The input option that lets FFmpeg and ffprobe read the input only as a local file: an upload
    /// that is really a playlist or a DASH manifest can't make them fetch other addresses (the
    /// security review before 0.2.0). Given before every input.
    /// </summary>
    public static readonly IReadOnlyList<string> LocalOnly = ["-protocol_whitelist", "file"];

    /// <summary>ffprobe's arguments for the first audio stream's codec, channels and length, as JSON.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Probe(string path) =>
    [
        "-v", "error",
        "-select_streams", "a:0",
        "-show_entries", "stream=codec_name,channels,duration:format=duration",
        "-of", "json",
        .. LocalOnly, FileUrl(path),
    ];

    /// <summary>
    /// ffprobe's arguments for what a keyframe scan needs first, as JSON: the first video stream's
    /// frame rate (<c>r_frame_rate</c>) and length, and the container's start time and length. A
    /// file without a video stream gives no stream.
    /// </summary>
    /// <param name="path">The video file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> VideoProbe(string path) =>
    [
        "-v", "error",
        "-select_streams", "v:0",
        "-show_entries", "stream=r_frame_rate,duration:format=start_time,duration",
        "-of", "json",
        .. LocalOnly, FileUrl(path),
    ];

    /// <summary>
    /// ffprobe's arguments for every packet of the first video stream, one line each:
    /// <c>pts_time,flags</c> (<c>0.041708,K__</c>; a <c>K</c> in the flags is a keyframe). ffprobe
    /// writes them as it reads the file, so they are read as they come.
    /// </summary>
    /// <param name="path">The video file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Packets(string path) =>
    [
        "-v", "error",
        "-select_streams", "v:0",
        "-show_entries", "packet=pts_time,flags",
        "-of", "csv=p=0",
        .. LocalOnly, FileUrl(path),
    ];

    /// <summary>
    /// FFmpeg's arguments to remux an upload: its first audio stream copied as it is
    /// (<c>-c copy</c>, never re-encoded) into Matroska audio, tagged with its language and title.
    /// </summary>
    /// <param name="input">The upload.</param>
    /// <param name="output">The temporary file beside the video (it exists: FFmpeg overwrites it).</param>
    /// <param name="language">A checked language.</param>
    /// <param name="title">A checked title, or null.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Remux(string input, string output, string language, string? title) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
        .. LocalOnly, "-i", FileUrl(input),
        "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
        "-c", "copy",
        .. Tags(language, title),
        "-f", "matroska", FileUrl(output),
    ];

    /// <summary>
    /// FFmpeg's arguments for an edit: the track through <paramref name="filterGraph"/>, encoded as
    /// <paramref name="encoding"/> says, into Matroska audio; progress as key=value lines on standard
    /// output (<c>-progress pipe:1</c>).
    /// </summary>
    /// <param name="input">The external audio file.</param>
    /// <param name="output">The temporary file beside the video (it exists: FFmpeg overwrites it).</param>
    /// <param name="filterGraph">The graph (<see cref="FilterGraph.Build"/>).</param>
    /// <param name="encoding">The encoding.</param>
    /// <param name="language">The track's language.</param>
    /// <param name="title">The track's title, or null.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Edit(string input, string output, string filterGraph, AudioEncoding encoding, string language, string? title)
    {
        List<string> arguments =
        [
            "-hide_banner", "-nostdin", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y",
            .. LocalOnly, "-i", FileUrl(input),
            "-filter_complex", filterGraph,
            "-map", FilterGraph.Output, "-map_metadata", "-1", "-map_chapters", "-1",
            "-c:a", encoding.Encoder,
        ];
        if (encoding.BitrateKbps is { } bitrate)
        {
            arguments.AddRange(["-b:a", bitrate.ToString(CultureInfo.InvariantCulture) + "k"]);
        }

        if (encoding.Channels is { } channels)
        {
            arguments.AddRange(["-ac", channels.ToString(CultureInfo.InvariantCulture)]);
        }

        arguments.AddRange(Tags(language, title));
        arguments.AddRange(["-f", "matroska", FileUrl(output)]);
        return arguments;
    }

    /// <summary>
    /// FFmpeg's arguments for a track's sound as a WAV on standard output: one audio stream of the
    /// file (<c>-map 0:a:N</c>), mono, 16-bit little-endian PCM at <paramref name="rate"/>, without
    /// metadata (so the header goes straight from <c>fmt</c> to <c>data</c>). Its length is unknown
    /// when FFmpeg writes the header, so the header doesn't give one.
    /// </summary>
    /// <param name="input">The video file (an embedded track) or the external file.</param>
    /// <param name="audioStream">Which of the file's audio streams, from 0.</param>
    /// <param name="rate">The sample rate (<see cref="Tracks.WaveRates"/>).</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Wave(string input, int audioStream, int rate) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error",
        .. LocalOnly, "-i", FileUrl(input),
        "-map", "0:a:" + audioStream.ToString(CultureInfo.InvariantCulture),
        "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
        "-ac", "1", "-ar", rate.ToString(CultureInfo.InvariantCulture), "-c:a", "pcm_s16le",
        "-fflags", "+bitexact", "-f", "wav", "pipe:1",
    ];

    /// <summary>A path as FFmpeg's <c>file:</c> URL.</summary>
    /// <param name="path">A full path.</param>
    /// <returns>The URL.</returns>
    public static string FileUrl(string path) => "file:" + path;

    private static IEnumerable<string> Tags(string language, string? title)
    {
        yield return "-metadata:s:a:0";
        yield return "language=" + language;
        if (title is not null)
        {
            yield return "-metadata:s:a:0";
            yield return "title=" + title;
        }
    }
}
