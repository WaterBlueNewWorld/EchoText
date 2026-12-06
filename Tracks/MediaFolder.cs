// EchoText — audio tracks beside the video for Jellyfin

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>
/// Where EchoText may write and delete: only in the folder of an item's own video file, and only
/// for a video inside one of the server's libraries. These checks are on the full paths, so a
/// name can't climb out of the folder, and a library at <c>/media/tv</c> doesn't cover
/// <c>/media/tv2</c>.
/// </summary>
public static class MediaFolder
{
    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Whether <paramref name="path"/> is below one of <paramref name="roots"/> (not one of them itself).</summary>
    /// <param name="path">A file.</param>
    /// <param name="roots">The libraries' folders.</param>
    /// <returns>True when it is inside one.</returns>
    public static bool IsInsideAny(string path, IEnumerable<string> roots) => roots.Any(root => IsInside(path, root));

    /// <summary>Whether <paramref name="path"/> is below the folder <paramref name="root"/>.</summary>
    /// <param name="path">A file.</param>
    /// <param name="root">A folder.</param>
    /// <returns>True when it is inside it.</returns>
    public static bool IsInside(string path, string root)
    {
        if (!Path.IsPathFullyQualified(path) || string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        var folder = Path.GetFullPath(root);
        var prefix = EndsInSeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return full.Length > prefix.Length && full.StartsWith(prefix, Comparison);
    }

    /// <summary>The folder of the video at <paramref name="videoPath"/>, as a full path.</summary>
    /// <param name="videoPath">The video file.</param>
    /// <returns>Its folder.</returns>
    public static string FolderOf(string videoPath) =>
        Path.GetDirectoryName(Path.GetFullPath(videoPath)) ?? throw new ArgumentException("A video file has a folder.", nameof(videoPath));

    /// <summary>
    /// The full path of a file called <paramref name="fileName"/> beside the video at
    /// <paramref name="videoPath"/>: null when the name isn't a plain file name, would land
    /// elsewhere, or is the video itself.
    /// </summary>
    /// <param name="videoPath">The video file.</param>
    /// <param name="fileName">A file name (no folder).</param>
    /// <returns>The path, or null.</returns>
    public static string? Beside(string videoPath, string fileName)
    {
        if (!IsPlainName(fileName))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(FolderOf(videoPath), fileName));
        return IsBeside(videoPath, full) ? full : null;
    }

    /// <summary>Whether <paramref name="path"/> is a file directly in the video's folder, other than the video.</summary>
    /// <param name="videoPath">The video file.</param>
    /// <param name="path">Another file.</param>
    /// <returns>True when it is beside the video.</returns>
    public static bool IsBeside(string videoPath, string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(full), FolderOf(videoPath), Comparison)
            && IsPlainName(Path.GetFileName(full))
            && !SamePath(full, videoPath);
    }

    /// <summary>Whether two paths name the same file (by their full paths).</summary>
    /// <param name="first">A path.</param>
    /// <param name="second">Another.</param>
    /// <returns>True when they are the same.</returns>
    public static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), Comparison);

    /// <summary>Whether <paramref name="name"/> is a file name and nothing more: no folder, no control character, not . or ...</summary>
    /// <param name="name">The name.</param>
    /// <returns>True when it is.</returns>
    public static bool IsPlainName(string name) =>
        name.Length > 0
        && name != "."
        && name != ".."
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && name.IndexOf(Path.DirectorySeparatorChar) < 0
        && name.IndexOf(Path.AltDirectorySeparatorChar) < 0
        && !name.Any(char.IsControl);

    private static bool EndsInSeparator(string folder) =>
        folder.EndsWith(Path.DirectorySeparatorChar) || folder.EndsWith(Path.AltDirectorySeparatorChar);
}
