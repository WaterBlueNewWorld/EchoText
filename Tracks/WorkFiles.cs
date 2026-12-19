// EchoText — audio tracks beside the video for Jellyfin

using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>An upload waiting in the plugin's data folder; disposing it deletes it.</summary>
public sealed class SpooledUpload : IDisposable
{
    internal SpooledUpload(string path, long length)
    {
        Path = path;
        Length = length;
    }

    /// <summary>Gets the file.</summary>
    public string Path { get; }

    /// <summary>Gets how many bytes it has.</summary>
    public long Length { get; }

    /// <inheritdoc />
    public void Dispose() => WorkFiles.TryDelete(Path);
}

/// <summary>
/// Where uploads wait to be remuxed: a folder of the plugin's data folder. An upload is copied there
/// from the request as it arrives, through a small buffer (never held in memory whole), and is
/// deleted once remuxed, refused or abandoned; the cleanup at startup deletes what a crash left.
/// </summary>
public sealed class UploadSpool
{
    /// <summary>How much must stay free on the spool's disk beyond an upload: 512 MiB.</summary>
    public const long MarginBytes = 512L * 1024 * 1024;

    private const int BufferSize = 81_920;
    private const string Extension = ".upload";

    private readonly Func<string, long?> _freeBytes;

    /// <summary>Creates the spool.</summary>
    /// <param name="folder">Its folder (created when needed).</param>
    /// <param name="freeBytes">How much is free on a folder's disk (null: unknown); the real disk's by default, the tests give their own.</param>
    public UploadSpool(string folder, Func<string, long?>? freeBytes = null)
    {
        Folder = folder;
        _freeBytes = freeBytes ?? FreeBytesAt;
    }

    /// <summary>Whether the spool's disk has room for <paramref name="length"/> bytes and <see cref="MarginBytes"/> more (an unknown length: the margin alone). True when the free space can't be read.</summary>
    /// <param name="length">The upload's declared length, when it has one.</param>
    /// <returns>Whether there is room.</returns>
    public bool HasRoomFor(long? length) =>
        _freeBytes(Folder) is not { } free || free - (length ?? 0) >= MarginBytes;

    /// <summary>The free space of the disk <paramref name="folder"/> is on: the mount with the longest root that holds it.</summary>
    /// <param name="folder">A folder.</param>
    /// <returns>The free bytes, or null when they can't be read.</returns>
    internal static long? FreeBytesAt(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && full.StartsWith(d.RootDirectory.FullName, comparison))
                .MaxBy(d => d.RootDirectory.FullName.Length);
            return drive?.AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Gets the spool's folder.</summary>
    public string Folder { get; }

    /// <summary>
    /// Copies <paramref name="body"/> to a new file in the spool, refusing it once it passes
    /// <paramref name="maxBytes"/>. Whatever happens before it is all there, the file is deleted.
    /// </summary>
    /// <param name="body">The request's body.</param>
    /// <param name="maxBytes">The most it may have.</param>
    /// <param name="cancellationToken">Stops it (the request was abandoned).</param>
    /// <returns>The file, or null when it was too big.</returns>
    public async Task<SpooledUpload?> ReceiveAsync(Stream body, long maxBytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, Guid.NewGuid().ToString("N") + Extension);
        var kept = false;
        try
        {
            long total = 0;
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        return null;
                    }

                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            kept = true;
            return new SpooledUpload(path, total);
        }
        finally
        {
            if (!kept)
            {
                WorkFiles.TryDelete(path);
            }
        }
    }

    /// <summary>Deletes every upload left in the spool (at startup, when none can be in use).</summary>
    public void CleanLeftovers()
    {
        if (!Directory.Exists(Folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(Folder, "*" + Extension))
        {
            WorkFiles.TryDelete(file);
        }
    }
}

/// <summary>
/// The temporary files EchoText writes beside a video before putting them in place
/// (<c>.echotext-&lt;32 hex&gt;.tmp</c>, hidden, so Jellyfin doesn't take them for media). Creating
/// one is also how a read-only folder is found out. Each is noted in a journal in the plugin's data
/// folder until it is gone, so the cleanup at startup deletes what a crash left, and nothing else.
/// </summary>
public sealed partial class TempFiles
{
    private const string Prefix = ".echotext-";
    private const string Suffix = ".tmp";
    private const string JournalExtension = ".path";

    /// <summary>Creates it.</summary>
    /// <param name="journalFolder">Where the journal is kept (created when needed).</param>
    public TempFiles(string journalFolder) => JournalFolder = journalFolder;

    /// <summary>Gets the journal's folder.</summary>
    public string JournalFolder { get; }

    /// <summary>Whether <paramref name="fileName"/> is the name of one of EchoText's temporary files.</summary>
    /// <param name="fileName">A file name.</param>
    /// <returns>True when it is.</returns>
    public static bool IsTempName(string fileName) => TempNamePattern().IsMatch(fileName);

    /// <summary>
    /// Creates an empty temporary file beside the video. When it can't (the folder is read-only, or
    /// EchoText may not write there), nothing is left behind.
    /// </summary>
    /// <param name="videoPath">The video file.</param>
    /// <returns>The file's full path, or null when the folder can't be written.</returns>
    public string? TryCreateBeside(string videoPath)
    {
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(MediaFolder.FolderOf(videoPath), Prefix + id + Suffix);
        try
        {
            // Inside the try: a full or read-only data folder is a refusal too, not an error.
            Directory.CreateDirectory(JournalFolder);
            File.WriteAllText(JournalEntry(id), path);
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            return path;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            WorkFiles.TryDelete(JournalEntry(id));
            return null;
        }
    }

    /// <summary>Deletes a temporary file, if it is still there (it isn't once put in place), and its journal entry.</summary>
    /// <param name="path">The file.</param>
    public void Delete(string path)
    {
        var name = Path.GetFileName(path);
        if (!IsTempName(name))
        {
            throw new ArgumentException("Only EchoText's own temporary files are deleted.", nameof(path));
        }

        WorkFiles.TryDelete(path);
        WorkFiles.TryDelete(JournalEntry(name[Prefix.Length..^Suffix.Length]));
    }

    /// <summary>Deletes the temporary files the journal names (at startup, when none can be in use), and the journal.</summary>
    public void CleanLeftovers()
    {
        if (!Directory.Exists(JournalFolder))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFiles(JournalFolder, "*" + JournalExtension))
        {
            string path;
            try
            {
                path = File.ReadAllText(entry).Trim();
            }
            catch (IOException)
            {
                continue;
            }

            if (Path.IsPathFullyQualified(path) && IsTempName(Path.GetFileName(path)))
            {
                WorkFiles.TryDelete(path);
            }

            WorkFiles.TryDelete(entry);
        }
    }

    private string JournalEntry(string id) => Path.Combine(JournalFolder, id + JournalExtension);

    [GeneratedRegex(@"^\.echotext-[0-9a-f]{32}\.tmp\z", RegexOptions.CultureInvariant)]
    private static partial Regex TempNamePattern();
}

/// <summary>What the work files share.</summary>
internal static class WorkFiles
{
    /// <summary>Deletes a file if it is there; a failure is left for the next cleanup.</summary>
    /// <param name="path">The file.</param>
    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the cleanup at startup.
        }
    }
}
