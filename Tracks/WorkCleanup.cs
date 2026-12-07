// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Jobs;
using Jellyfin.Plugin.EchoText.Keyframes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>
/// At startup, deletes what a crash or a stop left: uploads in the spool, and the temporary files
/// beside videos the journal names. When the server stops, cancels the edits running (which deletes
/// their temporary files) and the keyframe scans.
/// </summary>
public sealed class WorkCleanup : IHostedService
{
    private readonly UploadSpool _spool;
    private readonly TempFiles _temps;
    private readonly JobStore _jobs;
    private readonly KeyframeStore _keyframes;
    private readonly ILogger<WorkCleanup> _logger;

    /// <summary>Creates it (Jellyfin does, with its services).</summary>
    /// <param name="spool">Where uploads wait.</param>
    /// <param name="temps">The temporary files beside videos.</param>
    /// <param name="jobs">The edits.</param>
    /// <param name="keyframes">The keyframe scans.</param>
    /// <param name="logger">Where a cleanup that failed is logged.</param>
    public WorkCleanup(UploadSpool spool, TempFiles temps, JobStore jobs, KeyframeStore keyframes, ILogger<WorkCleanup> logger)
    {
        _spool = spool;
        _temps = temps;
        _jobs = jobs;
        _keyframes = keyframes;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _spool.CleanLeftovers();
            _temps.CleanLeftovers();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Couldn't clean up EchoText's leftover work files");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.WhenAll(_jobs.CancelAllAsync(), _keyframes.StopAsync());
}
