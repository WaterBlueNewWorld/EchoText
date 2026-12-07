// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Api;
using Jellyfin.Plugin.EchoText.Ffmpeg;
using Jellyfin.Plugin.EchoText.Jobs;
using Jellyfin.Plugin.EchoText.Keyframes;
using Jellyfin.Plugin.EchoText.Tracks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText;

/// <summary>
/// Adds EchoText's services to Jellyfin's: Jellyfin's FFmpeg behind a process runner
/// (<see cref="FfmpegTool"/>), the libraries (<see cref="JellyfinMediaItems"/>), who is an
/// administrator, the edits (<see cref="JobStore"/>), where uploads wait and the journal of
/// temporary files (both in the plugin's data folder), what the routes do
/// (<see cref="AudioService"/>), videos' keyframes (<see cref="KeyframeStore"/>, kept in Jellyfin's
/// cache folder, and <see cref="KeyframeService"/>), and the cleanup at startup and stop
/// (<see cref="WorkCleanup"/>).
/// Jellyfin finds this class in the plugin's assembly and calls it once at startup.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IProcessRunner, ProcessRunner>();
        serviceCollection.AddSingleton<IFfmpegPaths, JellyfinFfmpegPaths>();
        serviceCollection.AddSingleton<FfmpegTool>();
        serviceCollection.AddSingleton<IMediaItems, JellyfinMediaItems>();
        serviceCollection.AddSingleton<IAdministrators, JellyfinAdministrators>();
        serviceCollection.AddSingleton(services => new JobStore(TimeProvider.System, services.GetRequiredService<ILogger<JobStore>>()));
        serviceCollection.AddSingleton(_ => new UploadSpool(Path.Combine(Plugin.Instance!.DataFolderPath, "uploads")));
        serviceCollection.AddSingleton(_ => new TempFiles(Path.Combine(Plugin.Instance!.DataFolderPath, "pending")));
        serviceCollection.AddSingleton(services => new AudioService(
            services.GetRequiredService<IMediaItems>(),
            services.GetRequiredService<FfmpegTool>(),
            services.GetRequiredService<JobStore>(),
            services.GetRequiredService<UploadSpool>(),
            services.GetRequiredService<TempFiles>(),
            services.GetRequiredService<ILogger<AudioService>>()));
        serviceCollection.AddSingleton(services => new KeyframeStore(
            services.GetRequiredService<FfmpegTool>(),
            new KeyframeCache(Path.Combine(services.GetRequiredService<IApplicationPaths>().CachePath, "echotext", "keyframes")),
            TimeProvider.System,
            services.GetRequiredService<ILogger<KeyframeStore>>()));
        serviceCollection.AddSingleton<KeyframeService>();
        serviceCollection.AddHostedService<WorkCleanup>();
    }
}
