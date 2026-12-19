// EchoText — audio tracks beside the video for Jellyfin

namespace Jellyfin.Plugin.EchoText.Tracks;

/// <summary>
/// Why EchoText won't do something: the HTTP status, and <c>{"Error": code}</c> (with <c>"Field"</c>
/// for an edit). Every code is in README.md, "Refusals".
/// </summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Error">The code.</param>
/// <param name="Field">For <c>bad-edit</c>: the JSON field that is wrong, when one is.</param>
public sealed record Refusal(int Status, string Error, string? Field = null)
{
    /// <summary>Gets the refusal of a language that isn't three lower-case letters.</summary>
    public static Refusal BadLanguage { get; } = new(400, "bad-language");

    /// <summary>Gets the refusal of a title with a character that isn't allowed, or too long.</summary>
    public static Refusal BadTitle { get; } = new(400, "bad-title");

    /// <summary>Gets the refusal of a sample rate that isn't one of <see cref="WaveRates.Allowed"/>.</summary>
    public static Refusal BadRate { get; } = new(400, "bad-rate");

    /// <summary>Gets the refusal of a caller who isn't an administrator (an API key isn't one); for the keyframes, of an API key.</summary>
    public static Refusal NotAdmin { get; } = new(403, "not-admin");

    /// <summary>Gets the refusal of an item that isn't there, isn't a video file in a library, or has no such stream (or job); for the keyframes, also of one the user may not see.</summary>
    public static Refusal NotFound { get; } = new(404, "not-found");

    /// <summary>Gets the refusal of a file that is there already, without <c>replace</c>.</summary>
    public static Refusal Exists { get; } = new(409, "exists");

    /// <summary>Gets the refusal of a folder EchoText can't write in.</summary>
    public static Refusal ReadOnly { get; } = new(409, "read-only");

    /// <summary>Gets the refusal of a stream that isn't a file beside the video.</summary>
    public static Refusal NotExternal { get; } = new(409, "not-external");

    /// <summary>
    /// Gets the refusal of what would pile up: an edit, upload or delete while another of these runs
    /// for the item; an edit while two run, an upload while two run, or a WAV while four stream on the
    /// server; a keyframe scan while <see cref="Keyframes.KeyframeStore.MaxScans"/> run or wait.
    /// </summary>
    public static Refusal Busy { get; } = new(409, "busy");

    /// <summary>
    /// Gets the refusal of an upload the plugin's data folder has no room for: its size and
    /// <see cref="UploadSpool.MarginBytes"/> more must be free there (it is often Jellyfin's own
    /// config folder, beside its database).
    /// </summary>
    public static Refusal NoSpace { get; } = new(507, "no-space");

    /// <summary>Gets the refusal of an upload over 4 GiB.</summary>
    public static Refusal TooBig { get; } = new(413, "too-big");

    /// <summary>Gets the refusal of an upload FFmpeg can't remux as audio, or of a track whose sound FFmpeg fails to give.</summary>
    public static Refusal NotAudio { get; } = new(422, "not-audio");

    /// <summary>Gets the refusal of keyframes for an item or a file without a video stream.</summary>
    public static Refusal NotVideo { get; } = new(422, "not-video");

    /// <summary>Gets the refusal of keyframes for a video that isn't a plain local file (a <c>.strm</c> link, a disc folder, a placeholder).</summary>
    public static Refusal NotFile { get; } = new(422, "not-file");

    /// <summary>Gets the refusal of keyframes ffprobe couldn't read, or not within 15 minutes (remembered for 10 minutes).</summary>
    public static Refusal KeyframesFailed { get; } = new(422, "keyframes-failed");

    /// <summary>The refusal of an edit that can't be made.</summary>
    /// <param name="field">The JSON field that is wrong; null when the body isn't an edit at all.</param>
    /// <returns>The refusal.</returns>
    public static Refusal BadEdit(string? field) => new(400, "bad-edit", field);
}

/// <summary>What a request comes to: its answer, or why not.</summary>
/// <typeparam name="T">The answer.</typeparam>
public sealed class Outcome<T>
    where T : class
{
    private Outcome(T? value, Refusal? refusal)
    {
        Value = value;
        Refusal = refusal;
    }

    /// <summary>Gets the answer; null when refused.</summary>
    public T? Value { get; }

    /// <summary>Gets why not; null when answered.</summary>
    public Refusal? Refusal { get; }

    /// <summary>An answer.</summary>
    /// <param name="value">The answer.</param>
    public static implicit operator Outcome<T>(T value) => Of(value);

    /// <summary>A refusal.</summary>
    /// <param name="refusal">Why not.</param>
    public static implicit operator Outcome<T>(Refusal refusal) => Refused(refusal);

    /// <summary>An answer.</summary>
    /// <param name="value">The answer.</param>
    /// <returns>The outcome.</returns>
    public static Outcome<T> Of(T value) => new(value, null);

    /// <summary>A refusal.</summary>
    /// <param name="refusal">Why not.</param>
    /// <returns>The outcome.</returns>
    public static Outcome<T> Refused(Refusal refusal) => new(null, refusal);
}
