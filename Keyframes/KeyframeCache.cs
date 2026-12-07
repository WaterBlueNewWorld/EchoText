// EchoText — audio tracks beside the video for Jellyfin

using System.Text.Json;
using Jellyfin.Plugin.EchoText.Tracks;

namespace Jellyfin.Plugin.EchoText.Keyframes;

/// <summary>A file as it is now: its size and when it last changed. A changed or replaced file has another.</summary>
/// <param name="Size">Its size in bytes.</param>
/// <param name="ModifiedUtc">When it last changed (UTC).</param>
public readonly record struct FileStamp(long Size, DateTime ModifiedUtc)
{
    /// <summary>The stamp of the file at <paramref name="path"/>.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its stamp, or null when it isn't there (or can't be read).</returns>
    public static FileStamp? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// What a keyframe scan found for one file, as kept in the cache (one JSON file per item): the file
/// it is for (its path, size and last change), the cache's format, and the answer. It is used only
/// while all of them still match.
/// </summary>
public sealed record KeyframeEntry
{
    /// <summary>Gets the cache's format (<see cref="KeyframeCache.FormatVersion"/>) it was written in.</summary>
    public int Format { get; init; } = KeyframeCache.FormatVersion;

    /// <summary>Gets the video file's full path.</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Gets the file's size when it was read.</summary>
    public long Size { get; init; }

    /// <summary>Gets when the file had last changed when it was read (UTC).</summary>
    public DateTime Modified { get; init; }

    /// <summary>Gets a value indicating whether the file has no video stream (and so no keyframes).</summary>
    public bool NotVideo { get; init; }

    /// <summary>Gets the keyframes, in milliseconds, ascending.</summary>
    public IReadOnlyList<long> Keyframes { get; init; } = [];

    /// <summary>Gets the video stream's frame rate; null when unknown.</summary>
    public double? FrameRate { get; init; }

    /// <summary>Gets how long the file is, in milliseconds; null when unknown.</summary>
    public long? DurationMs { get; init; }

    /// <summary>An entry for the file at <paramref name="path"/> as <paramref name="stamp"/> says it was.</summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="stamp">Its size and last change.</param>
    /// <returns>The entry, without an answer yet.</returns>
    public static KeyframeEntry For(string path, FileStamp stamp) => new() { Path = path, Size = stamp.Size, Modified = stamp.ModifiedUtc };

    /// <summary>Whether this entry is for the file at <paramref name="path"/> as it is now, in this cache's format.</summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="stamp">Its size and last change now.</param>
    /// <returns>True when it may be used.</returns>
    public bool IsFor(string path, FileStamp stamp) =>
        Format == KeyframeCache.FormatVersion
        && Size == stamp.Size
        && Modified == stamp.ModifiedUtc
        && !string.IsNullOrEmpty(Path)
        && System.IO.Path.IsPathFullyQualified(Path)
        && MediaFolder.SamePath(Path, path);
}

/// <summary>
/// The keyframes found so far, kept on disk: one JSON file per item, <c>&lt;item id&gt;.json</c>, in a
/// folder of Jellyfin's cache. Each is written whole and then moved into place, so a reader never
/// sees half of one; a file that can't be read is taken as not there.
/// </summary>
public sealed class KeyframeCache
{
    /// <summary>The format of the cache's files: an entry in another format is read again from the video.</summary>
    public const int FormatVersion = 1;

    /// <summary>Creates it.</summary>
    /// <param name="folder">Its folder (created when needed).</param>
    public KeyframeCache(string folder) => Folder = folder;

    /// <summary>Gets the cache's folder.</summary>
    public string Folder { get; }

    /// <summary>The cache's file for an item.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>Its path.</returns>
    public string FileOf(Guid itemId) => Path.Combine(Folder, itemId.ToString("N") + ".json");

    /// <summary>The entry kept for an item, when it is for the file as it is now.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="path">Its video file's full path.</param>
    /// <param name="stamp">The file's size and last change now.</param>
    /// <returns>The entry, or null when there is none, it can't be read, or it is for another file or another version of it.</returns>
    public KeyframeEntry? Read(Guid itemId, string path, FileStamp stamp)
    {
        try
        {
            var file = FileOf(itemId);
            if (!File.Exists(file))
            {
                return null;
            }

            var entry = JsonSerializer.Deserialize<KeyframeEntry>(File.ReadAllText(file));
            return entry is not null && entry.IsFor(path, stamp) ? entry : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Keeps an item's entry, in place of the one before: written to a temporary file, then moved into place.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="entry">The entry.</param>
    /// <exception cref="IOException">The folder can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">EchoText may not write in the folder.</exception>
    public void Write(Guid itemId, KeyframeEntry entry)
    {
        Directory.CreateDirectory(Folder);
        var file = FileOf(itemId);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(entry));
            File.Move(temp, file, true);
        }
        finally
        {
            WorkFiles.TryDelete(temp);
        }
    }
}
