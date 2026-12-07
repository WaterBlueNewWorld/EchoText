// EchoText — audio tracks beside the video for Jellyfin

using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>One audio stream of a video, as Jellyfin lists it.</summary>
/// <param name="Index">Its index among the item's streams (what the routes take).</param>
/// <param name="Language">Its language, if known.</param>
/// <param name="Title">Its title, if any.</param>
/// <param name="Codec">Its codec, as FFmpeg names it.</param>
/// <param name="Channels">Its channels, if known.</param>
/// <param name="IsExternal">Whether it is a file of its own, beside the video or elsewhere.</param>
/// <param name="IsDefault">Whether it is the default track.</param>
/// <param name="Path">Its file, for an external stream.</param>
public sealed record AudioStream(int Index, string? Language, string? Title, string? Codec, int? Channels, bool IsExternal, bool IsDefault, string? Path);

/// <summary>A video file Jellyfin knows, as EchoText needs it.</summary>
/// <param name="Id">Its item id.</param>
/// <param name="Path">Its video file.</param>
/// <param name="RunTimeTicks">How long it is, when known (ticks of 100 ns).</param>
/// <param name="AudioStreams">Its audio streams, internal and external.</param>
public sealed record VideoItem(Guid Id, string Path, long? RunTimeTicks, IReadOnlyList<AudioStream> AudioStreams);

/// <summary>An item a user may see, as its keyframes need it.</summary>
/// <param name="Id">The item whose file it is (another version's own id, when another version was asked for).</param>
/// <param name="IsVideo">Whether it is a video at all.</param>
/// <param name="Path">
/// Its file, when it is a single local video file; null when it isn't (a <c>.strm</c> link, a disc
/// folder, a placeholder, a stream from elsewhere).
/// </param>
public sealed record UserVideo(Guid Id, bool IsVideo, string? Path);

/// <summary>What EchoText asks of Jellyfin's libraries. <see cref="JellyfinMediaItems"/> is the real one.</summary>
public interface IMediaItems
{
    /// <summary>The item, when it is a single video file (not a disc folder, a placeholder or a link), asked without a user (for administrators).</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The video, or null.</returns>
    VideoItem? FindVideo(Guid itemId);

    /// <summary>
    /// The item, or another version of it, when user <paramref name="userId"/> may see it (their
    /// libraries, parental controls): what Jellyfin's own routes would show them.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="mediaSourceId">
    /// A media source Jellyfin offers for the item (another version's id); null or the item's own
    /// id for the item's own file.
    /// </param>
    /// <param name="userId">The user.</param>
    /// <returns>What the user sees, or null when there is no such item or source, or they may not see it.</returns>
    UserVideo? FindForUser(Guid itemId, string? mediaSourceId, Guid userId);

    /// <summary>The folders of the server's libraries.</summary>
    /// <returns>Their full paths.</returns>
    IReadOnlyList<string> LibraryRoots();

    /// <summary>Has Jellyfin read the item's files again, so its list of streams shows what changed beside it.</summary>
    /// <param name="itemId">The item.</param>
    void Refresh(Guid itemId);
}

/// <summary>
/// <see cref="IMediaItems"/> on Jellyfin's own libraries: asked without a user for the audio routes
/// (only administrators reach them), and as the user for the keyframes. Built against 10.11, with
/// only what 12.x still has.
/// </summary>
public sealed class JellyfinMediaItems : IMediaItems
{
    private readonly ILibraryManager _libraries;
    private readonly IProviderManager _providers;
    private readonly IFileSystem _files;
    private readonly IUserManager _users;
    private readonly ILogger<JellyfinMediaItems> _logger;

    /// <summary>Creates it (Jellyfin does, with its services).</summary>
    /// <param name="libraries">The libraries.</param>
    /// <param name="providers">What refreshes an item.</param>
    /// <param name="files">The file system, which a refresh reads the item's folder from.</param>
    /// <param name="users">Jellyfin's users, for what one may see.</param>
    /// <param name="logger">Where refreshes are noted (ids only).</param>
    public JellyfinMediaItems(ILibraryManager libraries, IProviderManager providers, IFileSystem files, IUserManager users, ILogger<JellyfinMediaItems> logger)
    {
        _libraries = libraries;
        _providers = providers;
        _files = files;
        _users = users;
        _logger = logger;
    }

    /// <inheritdoc />
    public VideoItem? FindVideo(Guid itemId)
    {
        if (itemId == Guid.Empty
            || _libraries.GetItemById(itemId) is not Video video
            || video.IsVirtualItem
            || video.IsPlaceHolder
            || video.IsShortcut
            || video.VideoType != VideoType.VideoFile
            || !video.IsFileProtocol
            || string.IsNullOrEmpty(video.Path))
        {
            return null;
        }

        var streams = video.GetMediaStreams()
            .Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => new AudioStream(s.Index, s.Language, s.Title, s.Codec, s.Channels, s.IsExternal, s.IsDefault, s.Path))
            .ToList();
        return new VideoItem(video.Id, video.Path, video.RunTimeTicks, streams);
    }

    /// <inheritdoc />
    public UserVideo? FindForUser(Guid itemId, string? mediaSourceId, Guid userId)
    {
        // GetItemById with a user checks what that user may see; without one (an unknown user) it
        // wouldn't check at all, so an unknown user sees nothing.
        if (itemId == Guid.Empty
            || userId == Guid.Empty
            || _users.GetUserById(userId) is not { } user
            || _libraries.GetItemById<BaseItem>(itemId, user) is not { } item)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(mediaSourceId))
        {
            if (!Guid.TryParse(mediaSourceId, out var sourceId))
            {
                return null;
            }

            if (sourceId != item.Id)
            {
                // Another version: only one of the media sources Jellyfin offers for this item, and
                // only when the user may see that version too.
                if (!item.GetMediaSources(false).Any(source => Guid.TryParse(source.Id, out var id) && id == sourceId)
                    || _libraries.GetItemById<BaseItem>(sourceId, user) is not { } version)
                {
                    return null;
                }

                item = version;
            }
        }

        if (item is not Video video)
        {
            return new UserVideo(item.Id, false, null);
        }

        var plainFile = !video.IsVirtualItem
            && !video.IsPlaceHolder
            && !video.IsShortcut
            && video.VideoType == VideoType.VideoFile
            && video.IsFileProtocol
            && !string.IsNullOrEmpty(video.Path);
        return new UserVideo(video.Id, true, plainFile ? video.Path : null);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> LibraryRoots() => _libraries.GetVirtualFolders()
        .SelectMany(folder => folder.Locations ?? [])
        .Where(location => !string.IsNullOrWhiteSpace(location))
        .ToList();

    /// <inheritdoc />
    public void Refresh(Guid itemId)
    {
        // As "scan for new and updated files" does: what changed beside the file (its external
        // audio) is read again; metadata and pictures that are there already stay.
        _providers.QueueRefresh(
            itemId,
            new MetadataRefreshOptions(new DirectoryService(_files))
            {
                MetadataRefreshMode = MetadataRefreshMode.Default,
                ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                ReplaceAllMetadata = false,
                ReplaceAllImages = false,
            },
            RefreshPriority.High);
        _logger.LogInformation("Asked Jellyfin to refresh item {Item} for its audio tracks", itemId.ToString("N"));
    }
}
