// EchoText — audio tracks beside the video for Jellyfin

using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.EchoText.Api;

/// <summary><c>GET /EchoText/Info</c>: whether EchoText is there, its version and what it can do.</summary>
/// <param name="Version">Its version (four parts).</param>
/// <param name="Capabilities">What it can do, by name.</param>
public sealed record InfoAnswer(string Version, IReadOnlyList<string> Capabilities);

/// <summary><c>GET /EchoText/Items/{itemId}/Audio</c>: a video's audio tracks.</summary>
/// <param name="Tracks">Its audio streams, in Jellyfin's order.</param>
public sealed record TrackList(IReadOnlyList<Track> Tracks);

/// <summary>One audio track. Unknown values are left out, never sent as null.</summary>
/// <param name="Index">Its stream index (what the other routes take).</param>
/// <param name="Language">Its language.</param>
/// <param name="Title">Its title.</param>
/// <param name="Codec">Its codec.</param>
/// <param name="Channels">Its channels.</param>
/// <param name="External">Whether it is a file of its own.</param>
/// <param name="Default">Whether it is the default track.</param>
/// <param name="FileName">An external track's file name (never a folder); left out for others.</param>
public sealed record Track(
    int Index,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Codec,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Channels,
    bool External,
    bool Default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileName);

/// <summary><c>201</c> to an upload: the file put beside the video.</summary>
/// <param name="FileName">Its name.</param>
/// <param name="Index">Its stream index, once known; left out (Jellyfin lists it after its refresh).</param>
public sealed record UploadAnswer(
    string FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Index);

/// <summary><c>202</c> to an edit: the job that makes it (<c>GET /EchoText/Jobs/{jobId}</c>).</summary>
/// <param name="JobId">The job (32 hex digits).</param>
public sealed record JobStarted(string JobId);

/// <summary>
/// <c>200</c> to <c>GET /EchoText/Items/{itemId}/Keyframes</c>: the video's keyframes. Unlike the
/// other answers, <c>FrameRate</c> and <c>DurationMs</c> are always there, null when unknown.
/// </summary>
/// <param name="Keyframes">When each keyframe of the first video stream is shown, in whole milliseconds (rounded down) from the start of the file's timeline; ascending, no duplicates.</param>
/// <param name="FrameRate">The video stream's frame rate (<c>r_frame_rate</c>, worked out: 23.976… for 24000/1001); null when unknown.</param>
/// <param name="DurationMs">How long the file is, in milliseconds; null when unknown.</param>
public sealed record KeyframesAnswer(
    IReadOnlyList<long> Keyframes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? FrameRate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? DurationMs);

/// <summary><c>202</c> to <c>GET /EchoText/Items/{itemId}/Keyframes</c>: the scan runs, or waits its turn.</summary>
/// <param name="Progress">How far it is, from 0 to 1 (0 while it waits, or while the file's length is unknown).</param>
public sealed record ScanProgress(double Progress);

/// <summary>A refusal's body.</summary>
/// <param name="Error">The code (README.md, "Refusals").</param>
/// <param name="Field">For <c>bad-edit</c>, the field that is wrong; left out otherwise.</param>
public sealed record RefusalBody(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field);
