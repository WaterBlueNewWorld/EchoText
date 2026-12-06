// EchoText — audio tracks beside the video for Jellyfin

using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>A title the app gave, once checked: whether it may be used, and as what.</summary>
/// <param name="Ok">False when it has a character that isn't allowed, or is too long.</param>
/// <param name="Title">The title as it goes into the file name (trimmed, NFC); null when none was given.</param>
public readonly record struct TitleCheck(bool Ok, string? Title);

/// <summary>
/// How EchoText names the audio files it puts beside a video, the way Jellyfin finds external audio:
/// <c>&lt;video file name without extension&gt;.&lt;language&gt;[.&lt;title&gt;].mka</c>. Every part comes
/// from the video's own name or is checked here; nothing of a path ever comes from a request.
/// </summary>
public static partial class TrackNames
{
    /// <summary>The longest title, in characters.</summary>
    public const int MaxTitleLength = 40;

    /// <summary>The longest file name most file systems take, in UTF-8 bytes.</summary>
    public const int MaxFileNameBytes = 255;

    /// <summary>The extension of every file EchoText writes: Matroska audio.</summary>
    public const string Extension = ".mka";

    /// <summary>ISO 639-2 for "undetermined": the language of a track whose language isn't known.</summary>
    public const string Undetermined = "und";

    /// <summary>Whether <paramref name="language"/> is three lower-case ASCII letters (an ISO 639-2 code).</summary>
    /// <param name="language">What the app gave.</param>
    /// <returns>True when it may go into a file name.</returns>
    public static bool IsLanguage(string? language) => language is not null && LanguagePattern().IsMatch(language);

    /// <summary>
    /// Checks a title: letters, the digits 0 to 9, spaces, <c>-</c> and <c>_</c>, at most
    /// <see cref="MaxTitleLength"/> characters. Spaces at either end are dropped (those inside are
    /// kept), and a title that is empty then is no title.
    /// </summary>
    /// <param name="title">What the app gave, if anything.</param>
    /// <returns>Whether it may be used, and the title to use.</returns>
    public static TitleCheck CheckTitle(string? title)
    {
        var trimmed = title?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new TitleCheck(true, null);
        }

        var normal = trimmed.Normalize(NormalizationForm.FormC);
        return normal.Length <= MaxTitleLength && TitlePattern().IsMatch(normal)
            ? new TitleCheck(true, normal)
            : new TitleCheck(false, null);
    }

    /// <summary>The name of an audio file beside the video at <paramref name="videoPath"/>.</summary>
    /// <param name="videoPath">The video file.</param>
    /// <param name="language">A checked language (<see cref="IsLanguage"/>).</param>
    /// <param name="title">A checked title (<see cref="CheckTitle"/>), or null.</param>
    /// <returns>The file name, without a folder.</returns>
    public static string For(string videoPath, string language, string? title) =>
        Path.GetFileNameWithoutExtension(videoPath) + "." + language + (title is null ? string.Empty : "." + title) + Extension;

    /// <summary>
    /// The name of the file an edit writes. A new file (<paramref name="replace"/> false) needs a
    /// title and a name other than the edited file's. One that replaces the edited file keeps its
    /// name with <see cref="Extension"/>, or takes the title's name when a title is given.
    /// </summary>
    /// <param name="videoPath">The video file.</param>
    /// <param name="sourceFileName">The edited file's name.</param>
    /// <param name="language">The edited track's language (<see cref="LanguageFor"/>).</param>
    /// <param name="title">A checked title, or null.</param>
    /// <param name="replace">Whether the result replaces the edited file.</param>
    /// <returns>The name, or null when the title is missing or names the edited file.</returns>
    public static string? ForEdit(string videoPath, string sourceFileName, string language, string? title, bool replace)
    {
        if (replace)
        {
            return title is null ? Path.ChangeExtension(sourceFileName, Extension) : For(videoPath, language, title);
        }

        if (title is null)
        {
            return null;
        }

        var name = For(videoPath, language, title);
        return string.Equals(name, sourceFileName, StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    /// <summary>Whether a file name is short enough for the file system (<see cref="MaxFileNameBytes"/> UTF-8 bytes).</summary>
    /// <param name="fileName">The name.</param>
    /// <returns>True when it fits.</returns>
    public static bool Fits(string fileName) => Encoding.UTF8.GetByteCount(fileName) <= MaxFileNameBytes;

    /// <summary>
    /// The language of an audio file beside a video, for the name of a file made from it: what
    /// Jellyfin says, else the part of the file name after the video's name, else <see cref="Undetermined"/>.
    /// </summary>
    /// <param name="streamLanguage">The stream's language, as Jellyfin lists it.</param>
    /// <param name="videoPath">The video file.</param>
    /// <param name="fileName">The audio file's name.</param>
    /// <returns>Three lower-case letters.</returns>
    public static string LanguageFor(string? streamLanguage, string videoPath, string fileName)
    {
        var listed = streamLanguage?.ToLowerInvariant();
        if (IsLanguage(listed))
        {
            return listed!;
        }

        var stem = Path.GetFileNameWithoutExtension(videoPath) + ".";
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (name.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
        {
            var part = name[stem.Length..].Split('.')[0].ToLowerInvariant();
            if (IsLanguage(part))
            {
                return part;
            }
        }

        return Undetermined;
    }

    // \z, not $: $ also matches before a final line feed.
    [GeneratedRegex(@"^[a-z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LanguagePattern();

    [GeneratedRegex(@"^[\p{L}0-9 _-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex TitlePattern();
}
