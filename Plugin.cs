// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.EchoText;

/// <summary>
/// EchoText. It puts an audio track beside a video (a file next to it, which Jellyfin lists as an
/// external audio stream), removes one, and edits one with Jellyfin's own FFmpeg into a new file,
/// for administrators; and it gives a video's keyframes to any user who may manage subtitles (the
/// routes under <c>/EchoText</c>, README.md). It has no page in Jellyfin's dashboard and no settings yet.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>
{
    /// <summary>Stable plugin id. Never change it: Jellyfin keys installs and settings by it.</summary>
    public static readonly Guid PluginId = Guid.Parse("50974e64-c20d-4226-b4a6-3c0de76b9cff");

    /// <summary>Creates the plugin (Jellyfin does, when it loads it).</summary>
    /// <param name="applicationPaths">The server's paths.</param>
    /// <param name="xmlSerializer">Reads and writes the settings file.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>Gets the plugin Jellyfin loaded (its data folder, where uploads wait).</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "EchoText";

    /// <inheritdoc />
    public override Guid Id => PluginId;

    /// <inheritdoc />
    public override string Description =>
        "Audio tracks beside the video: upload one next to a video file, remove one, or fix one's timing, speed and volume with Jellyfin's FFmpeg (administrators only). And a video's keyframes, for subtitle editors.";
}
