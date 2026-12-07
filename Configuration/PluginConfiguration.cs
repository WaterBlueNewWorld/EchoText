// EchoText — audio tracks beside the video for Jellyfin

using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.EchoText.Configuration;

/// <summary>
/// EchoText's settings file. It has none yet: the limits (4 GiB uploads, two edits at a time, 30
/// minutes per FFmpeg run, one keyframe scan at a time of 15 minutes at most) are fixed in the code
/// and named in README.md.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
}
