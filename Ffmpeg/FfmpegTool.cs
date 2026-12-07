// EchoText — audio tracks beside the video for Jellyfin

using System.Text;
using Jellyfin.Plugin.EchoText.Tracks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>Where Jellyfin's own FFmpeg and ffprobe are. <see cref="JellyfinFfmpegPaths"/> is the real one.</summary>
public interface IFfmpegPaths
{
    /// <summary>Gets FFmpeg's path; empty when Jellyfin has none.</summary>
    string EncoderPath { get; }

    /// <summary>Gets ffprobe's path; empty when Jellyfin has none.</summary>
    string ProbePath { get; }
}

/// <summary>
/// <see cref="IFfmpegPaths"/> from Jellyfin's media encoder: the FFmpeg it uses for transcoding
/// (and its ffprobe), read each time, so a change in Jellyfin's settings applies. Never a system FFmpeg.
/// </summary>
public sealed class JellyfinFfmpegPaths : IFfmpegPaths
{
    private readonly IMediaEncoder _encoder;

    /// <summary>Creates it (Jellyfin does, with its services).</summary>
    /// <param name="encoder">Jellyfin's media encoder.</param>
    public JellyfinFfmpegPaths(IMediaEncoder encoder) => _encoder = encoder;

    /// <inheritdoc />
    public string EncoderPath => _encoder.EncoderPath ?? string.Empty;

    /// <inheritdoc />
    public string ProbePath => _encoder.ProbePath ?? string.Empty;
}

/// <summary>How an FFmpeg run ended.</summary>
public enum RunOutcome
{
    /// <summary>It made its output.</summary>
    Done,

    /// <summary>It failed (FFmpeg said so, or couldn't start).</summary>
    Failed,

    /// <summary>It took longer than its timeout (<see cref="FfmpegTool.RunTimeout"/>; <see cref="FfmpegTool.KeyframeScanTimeout"/> for a keyframe scan).</summary>
    TimedOut,

    /// <summary>It was cancelled.</summary>
    Cancelled,
}

/// <summary>
/// What EchoText asks of Jellyfin's ffprobe and FFmpeg: a file's first audio stream, a remux, an
/// edit, a track's sound, a video's keyframes. Each is a child process with an argument list
/// (<see cref="FfmpegArguments"/>), a timeout and cancellation (<see cref="IProcessRunner"/>).
/// </summary>
public sealed class FfmpegTool
{
    /// <summary>The longest a remux or an edit may take.</summary>
    public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The longest ffprobe may take for a file's streams.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(1);

    /// <summary>The longest ffprobe may take to read every packet of a video, for its keyframes.</summary>
    public static readonly TimeSpan KeyframeScanTimeout = TimeSpan.FromMinutes(15);

    private readonly IFfmpegPaths _paths;
    private readonly IProcessRunner _runner;
    private readonly ILogger<FfmpegTool> _logger;

    /// <summary>Creates it.</summary>
    /// <param name="paths">Where Jellyfin's FFmpeg is.</param>
    /// <param name="runner">What runs it.</param>
    /// <param name="logger">Where failures are logged, with what FFmpeg said.</param>
    public FfmpegTool(IFfmpegPaths paths, IProcessRunner runner, ILogger<FfmpegTool> logger)
    {
        _paths = paths;
        _runner = runner;
        _logger = logger;
    }

    /// <summary>The first audio stream of the file at <paramref name="path"/>, as ffprobe sees it.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>The stream, or null when ffprobe can't tell.</returns>
    public async Task<AudioProbe?> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var json = new StringBuilder();
        var result = await _runner.RunAsync(
            new ProcessRun(Program(_paths.ProbePath, "ffprobe"), FfmpegArguments.Probe(path), ProbeTimeout),
            line => json.AppendLine(line),
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            _logger.LogWarning("ffprobe couldn't read {File} (exit {Exit}): {Error}", Path.GetFileName(path), result.ExitCode, result.ErrorTail);
            return null;
        }

        return FfmpegOutput.ReadProbe(json.ToString());
    }

    /// <summary>The first video stream of the file at <paramref name="path"/>, as ffprobe sees it (<see cref="FfmpegArguments.VideoProbe"/>).</summary>
    /// <param name="path">The video file.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>What ffprobe says, or null when it failed, took too long or was stopped.</returns>
    public async Task<VideoProbe?> ProbeVideoAsync(string path, CancellationToken cancellationToken)
    {
        var json = new StringBuilder();
        var result = await _runner.RunAsync(
            new ProcessRun(Program(_paths.ProbePath, "ffprobe"), FfmpegArguments.VideoProbe(path), ProbeTimeout),
            line => json.AppendLine(line),
            cancellationToken).ConfigureAwait(false);
        if (result.Cancelled)
        {
            return null;
        }

        if (!result.Succeeded)
        {
            _logger.LogWarning("ffprobe couldn't read the video of {File} (exit {Exit}): {Error}", Path.GetFileName(path), result.ExitCode, result.ErrorTail);
            return null;
        }

        return FfmpegOutput.ReadVideoProbe(json.ToString());
    }

    /// <summary>
    /// Reads every packet of the file's first video stream with ffprobe (<see cref="FfmpegArguments.Packets"/>),
    /// handing each line to <paramref name="onLine"/> as ffprobe writes it, for at most
    /// <see cref="KeyframeScanTimeout"/>.
    /// </summary>
    /// <param name="path">The video file.</param>
    /// <param name="onLine">Takes each packet's line, in order.</param>
    /// <param name="cancellationToken">Stops it (the server is stopping).</param>
    /// <returns>How it ended.</returns>
    public async Task<RunOutcome> ScanPacketsAsync(string path, Action<string> onLine, CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(
            new ProcessRun(Program(_paths.ProbePath, "ffprobe"), FfmpegArguments.Packets(path), KeyframeScanTimeout),
            onLine,
            cancellationToken).ConfigureAwait(false);
        return Outcome(result, "ffprobe", "keyframe scan", KeyframeScanTimeout);
    }

    /// <summary>Remuxes an upload into Matroska audio (<see cref="FfmpegArguments.Remux"/>).</summary>
    /// <param name="input">The upload.</param>
    /// <param name="output">The temporary file beside the video.</param>
    /// <param name="language">A checked language.</param>
    /// <param name="title">A checked title, or null.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>How it ended.</returns>
    public async Task<RunOutcome> RemuxAsync(string input, string output, string language, string? title, CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(
            new ProcessRun(Program(_paths.EncoderPath, "FFmpeg"), FfmpegArguments.Remux(input, output, language, title), RunTimeout),
            null,
            cancellationToken).ConfigureAwait(false);
        return Outcome(result, "FFmpeg", "remux", RunTimeout);
    }

    /// <summary>Edits a track into a new file (<see cref="FfmpegArguments.Edit"/>), saying how far it is as it goes.</summary>
    /// <param name="plan">The checked edit.</param>
    /// <param name="encoding">How to encode it.</param>
    /// <param name="input">The external audio file.</param>
    /// <param name="output">The temporary file beside the video.</param>
    /// <param name="language">The track's language.</param>
    /// <param name="title">The track's title, or null.</param>
    /// <param name="progress">Called with how much is done, from 0 to 1, when the result's length is known.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>How it ended.</returns>
    public async Task<RunOutcome> EditAsync(EditPlan plan, AudioEncoding encoding, string input, string output, string language, string? title, Action<double> progress, CancellationToken cancellationToken)
    {
        var expected = plan.ExpectedMs;
        var arguments = FfmpegArguments.Edit(input, output, FilterGraph.Build(plan), encoding, language, title);
        var result = await _runner.RunAsync(
            new ProcessRun(Program(_paths.EncoderPath, "FFmpeg"), arguments, RunTimeout),
            line =>
            {
                if (expected is { } length && FfmpegOutput.ProgressMicroseconds(line) is { } done)
                {
                    progress(FfmpegOutput.Fraction(done, length));
                }
            },
            cancellationToken).ConfigureAwait(false);
        return Outcome(result, "FFmpeg", "edit", RunTimeout);
    }

    /// <summary>
    /// A track's sound as a WAV (<see cref="FfmpegArguments.Wave"/>), handed to <paramref name="onOutput"/>
    /// as FFmpeg writes it; FFmpeg is killed at once when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="input">The video file or the external file.</param>
    /// <param name="audioStream">Which of the file's audio streams, from 0.</param>
    /// <param name="rate">The sample rate.</param>
    /// <param name="onOutput">Takes each piece of the WAV, in order.</param>
    /// <param name="cancellationToken">Stops it (the client went away).</param>
    /// <returns>How it ended.</returns>
    public async Task<RunOutcome> WaveAsync(string input, int audioStream, int rate, Func<ReadOnlyMemory<byte>, CancellationToken, Task> onOutput, CancellationToken cancellationToken)
    {
        var result = await _runner.StreamAsync(
            new ProcessRun(Program(_paths.EncoderPath, "FFmpeg"), FfmpegArguments.Wave(input, audioStream, rate), RunTimeout),
            onOutput,
            cancellationToken).ConfigureAwait(false);
        return Outcome(result, "FFmpeg", "wave", RunTimeout);
    }

    private static string Program(string path, string what) =>
        string.IsNullOrWhiteSpace(path)
            ? throw new InvalidOperationException($"Jellyfin has no {what} set (Dashboard, Playback, Transcoding).")
            : path;

    private RunOutcome Outcome(ProcessResult result, string program, string what, TimeSpan timeout)
    {
        if (result.Cancelled)
        {
            return RunOutcome.Cancelled;
        }

        if (result.TimedOut)
        {
            _logger.LogWarning("{Program}'s {What} took longer than {Minutes} minutes and was stopped", program, what, timeout.TotalMinutes);
            return RunOutcome.TimedOut;
        }

        if (result.ExitCode != 0)
        {
            _logger.LogWarning("{Program}'s {What} failed (exit {Exit}): {Error}", program, what, result.ExitCode, result.ErrorTail);
            return RunOutcome.Failed;
        }

        return RunOutcome.Done;
    }
}
