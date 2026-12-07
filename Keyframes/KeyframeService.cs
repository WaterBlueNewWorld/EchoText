// EchoText — audio tracks beside the video for Jellyfin

using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Keyframes;

/// <summary>
/// What the keyframes route does, once the caller is known to be a user (not an API key): finds the
/// item as that user may see it, checks it is a plain local video file inside a library, and asks
/// the <see cref="KeyframeStore"/> for its keyframes. An item the user may not see is
/// <c>not-found</c>, like one that isn't there.
/// </summary>
public sealed class KeyframeService
{
    private readonly IMediaItems _items;
    private readonly KeyframeStore _store;

    /// <summary>Creates the service.</summary>
    /// <param name="items">Jellyfin's libraries.</param>
    /// <param name="store">The scans and what they found.</param>
    public KeyframeService(IMediaItems items, KeyframeStore store)
    {
        _items = items;
        _store = store;
    }

    /// <summary>
    /// The keyframes of an item's video, or of another version of it: the keyframes, how far their
    /// scan is, or why not (<c>not-found</c>, <c>not-video</c>, <c>not-file</c>, <c>keyframes-failed</c>).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="mediaSourceId">One of the item's media sources; null for its own file.</param>
    /// <param name="userId">Who asks.</param>
    /// <returns>The reply.</returns>
    public KeyframeReply Find(Guid itemId, string? mediaSourceId, Guid userId)
    {
        if (itemId == Guid.Empty || userId == Guid.Empty || _items.FindForUser(itemId, mediaSourceId, userId) is not { } seen)
        {
            return Refusal.NotFound;
        }

        if (!seen.IsVideo)
        {
            return Refusal.NotVideo;
        }

        if (seen.Path is not { } path
            || !Path.IsPathFullyQualified(path)
            || !MediaFolder.IsInsideAny(path, _items.LibraryRoots())
            || !File.Exists(path))
        {
            return Refusal.NotFile;
        }

        return _store.Get(seen.Id, Path.GetFullPath(path));
    }
}
