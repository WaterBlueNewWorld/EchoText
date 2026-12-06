// EchoText — audio tracks beside the video for Jellyfin

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Jellyfin.Plugin.EchoText.Ffmpeg;

/// <summary>A program to run: the program, its arguments one by one, and how long it may take.</summary>
/// <param name="FileName">The program (Jellyfin's ffprobe or FFmpeg).</param>
/// <param name="Arguments">Its arguments, each passed as it is.</param>
/// <param name="Timeout">How long it may run before it is stopped.</param>
public sealed record ProcessRun(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout);

/// <summary>How a program ended.</summary>
/// <param name="ExitCode">Its exit code; -1 when it didn't start or was stopped.</param>
/// <param name="TimedOut">Whether it was stopped for taking too long.</param>
/// <param name="Cancelled">Whether it was stopped because it was cancelled.</param>
/// <param name="ErrorTail">The end of what it wrote on standard error (for the server's log only).</param>
public sealed record ProcessResult(int ExitCode, bool TimedOut, bool Cancelled, string ErrorTail)
{
    /// <summary>Gets a value indicating whether it ran to the end and said all went well.</summary>
    public bool Succeeded => ExitCode == 0 && !TimedOut && !Cancelled;
}

/// <summary>Runs a program as a child process. <see cref="ProcessRunner"/> is the real one; tests use a fake.</summary>
public interface IProcessRunner
{
    /// <summary>Runs <paramref name="run"/> to its end, its timeout or its cancellation, whichever comes first.</summary>
    /// <param name="run">What to run.</param>
    /// <param name="onOutputLine">Called with each line it writes on standard output, if given.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>How it ended; never throws for a program that fails, times out or is cancelled.</returns>
    Task<ProcessResult> RunAsync(ProcessRun run, Action<string>? onOutputLine, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IProcessRunner"/> with <see cref="Process"/>: no shell (<see cref="ProcessStartInfo.UseShellExecute"/>
/// off, the arguments as a list, each passed as it is), standard input closed at once, and the
/// whole process tree killed at the timeout or on cancellation.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private const int ErrorTailLength = 4000;
    private static readonly TimeSpan AfterKill = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public async Task<ProcessResult> RunAsync(ProcessRun run, Action<string>? onOutputLine, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ProcessResult(-1, false, true, string.Empty);
        }

        var info = new ProcessStartInfo(run.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in run.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            return new ProcessResult(-1, false, false, e.Message);
        }

        process.StandardInput.Close();
        var errors = new TextTail(ErrorTailLength);
        var output = PumpAsync(process.StandardOutput, onOutputLine);
        var errorOutput = PumpAsync(process.StandardError, errors.Add);

        using var timeout = new CancellationTokenSource(run.Timeout);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await process.WaitForExitAsync(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            try
            {
                await Task.WhenAll(output, errorOutput).WaitAsync(AfterKill, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Something still holds its pipes: what it wrote no longer matters.
            }

            var cancelled = cancellationToken.IsCancellationRequested;
            return new ProcessResult(-1, !cancelled, cancelled, errors.Text);
        }

        await Task.WhenAll(output, errorOutput).ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, false, false, errors.Text);
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(AfterKill);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // It ended on its own meanwhile.
        }
    }

    private static async Task PumpAsync(StreamReader reader, Action<string>? onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            onLine?.Invoke(line);
        }
    }

    /// <summary>The last characters of what a program wrote, line by line.</summary>
    private sealed class TextTail(int length)
    {
        private readonly StringBuilder _text = new();
        private readonly object _lock = new();

        public string Text
        {
            get
            {
                lock (_lock)
                {
                    return _text.ToString();
                }
            }
        }

        public void Add(string line)
        {
            lock (_lock)
            {
                _text.Append(line).Append('\n');
                if (_text.Length > length)
                {
                    _text.Remove(0, _text.Length - length);
                }
            }
        }
    }
}
