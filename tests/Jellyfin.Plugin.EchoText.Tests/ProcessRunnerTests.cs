// EchoText — audio tracks beside the video for Jellyfin

using System.Diagnostics;
using Jellyfin.Plugin.EchoText.Ffmpeg;

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>
/// The real process runner, with real programs: git (which the repository needs anyway) and a
/// program that waits (ping on Windows, sleep elsewhere).
/// </summary>
public sealed class ProcessRunnerTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(1);
    private readonly ProcessRunner _runner = new();

    private static ProcessRun Waiting(TimeSpan timeout) => OperatingSystem.IsWindows()
        ? new ProcessRun("ping", ["-n", "30", "127.0.0.1"], timeout)
        : new ProcessRun("sleep", ["30"], timeout);

    /// <summary>How many of the waiting programs started since <paramref name="since"/> still run, after up to 5 s.</summary>
    private static async Task<int> StillRunning(DateTime since)
    {
        var name = OperatingSystem.IsWindows() ? "ping" : "sleep";
        var count = 0;
        for (var i = 0; i < 50; i++)
        {
            count = Process.GetProcessesByName(name).Count(p => StartedAt(p) >= since);
            if (count == 0)
            {
                return 0;
            }

            await Task.Delay(100);
        }

        return count;
    }

    private static DateTime StartedAt(Process process)
    {
        try
        {
            return process.HasExited ? DateTime.MinValue : process.StartTime;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return DateTime.MinValue;
        }
    }

    [Fact]
    public async Task ArgumentsReachTheProgramAsTheyAreWithNoShell()
    {
        var lines = new List<string>();
        var result = await _runner.RunAsync(
            new ProcessRun("git", ["rev-parse", "--sq-quote", "a b", "c;d", "$HOME", "&&", "x|y", "\"q\""], Long),
            lines.Add,
            CancellationToken.None);
        Assert.True(result.Succeeded, result.ErrorTail);
        var output = string.Join("\n", lines);
        Assert.Contains("'a b'", output, StringComparison.Ordinal);
        Assert.Contains("'c;d'", output, StringComparison.Ordinal);
        Assert.Contains("'$HOME'", output, StringComparison.Ordinal);
        Assert.Contains("'&&'", output, StringComparison.Ordinal);
        Assert.Contains("'x|y'", output, StringComparison.Ordinal);
        Assert.Contains("'\"q\"'", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailureGivesItsExitCodeAndWhatItSaid()
    {
        var result = await _runner.RunAsync(new ProcessRun("git", ["--echotext-no-such-option"], Long), null, CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.NotEmpty(result.ErrorTail);
    }

    [Fact]
    public async Task AProgramThatIsntThereFailsWithoutThrowing()
    {
        var result = await _runner.RunAsync(new ProcessRun("echotext-no-such-program", [], Long), null, CancellationToken.None);
        Assert.Equal((-1, false, false), (result.ExitCode, result.TimedOut, result.Cancelled));
    }

    [Fact]
    public async Task ItIsStoppedAtItsTimeout()
    {
        var clock = Stopwatch.StartNew();
        var since = DateTime.Now;
        var result = await _runner.RunAsync(Waiting(TimeSpan.FromMilliseconds(500)), null, CancellationToken.None);
        Assert.Equal(0, await StillRunning(since));
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.False(result.Succeeded);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task ItIsStoppedWhenCancelled()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var clock = Stopwatch.StartNew();
        var since = DateTime.Now;
        var result = await _runner.RunAsync(Waiting(Long), null, cancel.Token);
        Assert.Equal(0, await StillRunning(since));
        Assert.True(result.Cancelled);
        Assert.False(result.TimedOut);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task NothingStartsOnceCancelled()
    {
        var result = await _runner.RunAsync(new ProcessRun("git", ["--version"], Long), null, new CancellationToken(true));
        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task StreamingHandsOverTheBytesAsTheyCome()
    {
        var received = new MemoryStream();
        var pieces = 0;
        var result = await _runner.StreamAsync(
            new ProcessRun("git", ["--version"], Long),
            async (chunk, token) =>
            {
                pieces++;
                await received.WriteAsync(chunk, token);
            },
            CancellationToken.None);
        Assert.True(result.Succeeded, result.ErrorTail);
        Assert.True(pieces >= 1);
        Assert.StartsWith("git version", System.Text.Encoding.UTF8.GetString(received.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingStopsAtOnceWhenCancelledEvenWithNothingToRead()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var clock = Stopwatch.StartNew();
        var since = DateTime.Now;
        var result = await _runner.StreamAsync(Waiting(Long), (_, _) => Task.CompletedTask, cancel.Token);
        Assert.Equal(0, await StillRunning(since));
        Assert.True(result.Cancelled);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task StreamingStopsAtItsTimeout()
    {
        var since = DateTime.Now;
        var result = await _runner.StreamAsync(Waiting(TimeSpan.FromMilliseconds(500)), (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(0, await StillRunning(since));
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
    }

    [Fact]
    public async Task AFailedWriteStopsTheProgramAndIsThrown()
    {
        await Assert.ThrowsAsync<IOException>(() => _runner.StreamAsync(
            new ProcessRun("git", ["--version"], Long),
            (_, _) => throw new IOException("The client went away."),
            CancellationToken.None));
    }

    [Fact]
    public async Task StreamingAProgramThatIsntThereFails()
    {
        var result = await _runner.StreamAsync(new ProcessRun("echotext-no-such-program", [], Long), (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal((-1, false, false), (result.ExitCode, result.TimedOut, result.Cancelled));
    }
}
