// EchoText — audio tracks beside the video for Jellyfin

using System.Globalization;
using Jellyfin.Plugin.EchoText.Jobs;
using Jellyfin.Plugin.EchoText.Keyframes;
using Jellyfin.Plugin.EchoText.Tracks;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Jellyfin.Plugin.EchoText.Api;

/// <summary>
/// EchoText's routes, under <c>/EchoText</c> (README.md, "Routes"). <c>Info</c> is for any signed-in
/// user; <c>Keyframes</c> for any user Jellyfin lets manage subtitles (its <c>SubtitleManagement</c>
/// policy; never an API key), for items that user may see; every other route is for administrators
/// only: Jellyfin's <c>RequiresElevation</c> policy, and then a user who is an administrator (never an
/// API key). Ids and stream indexes are the only things a request names; files are named by EchoText.
/// Refusals answer <c>{"Error": code}</c>.
/// </summary>
/// <remarks>
/// Not an <c>[ApiController]</c>: a body that isn't an edit is refused as <c>bad-edit</c> like any
/// other, not with ASP.NET's own 400, and an upload's body is read here, as it arrives.
/// </remarks>
[Route("EchoText")]
public class EchoTextController : ControllerBase
{
    /// <summary>What this version can do, by name, so the app offers only that.</summary>
    public static readonly IReadOnlyList<string> Capabilities = ["audioUpload", "audioDelete", "audioEdit", "audioWave", "keyframes"];

    /// <summary>How long a client should wait before asking again while keyframes are read, in seconds (<c>Retry-After</c>).</summary>
    public const int KeyframesRetryAfterSeconds = 2;

    private readonly AudioService _audio;
    private readonly JobStore _jobs;
    private readonly KeyframeService _keyframes;
    private readonly IAdministrators _administrators;
    private readonly IAuthorizationContext _auth;

    /// <summary>Creates the controller.</summary>
    /// <param name="audio">What the audio routes do.</param>
    /// <param name="jobs">The edits.</param>
    /// <param name="keyframes">What the keyframes route does.</param>
    /// <param name="administrators">Who is an administrator.</param>
    /// <param name="auth">Who is asking.</param>
    public EchoTextController(AudioService audio, JobStore jobs, KeyframeService keyframes, IAdministrators administrators, IAuthorizationContext auth)
    {
        _audio = audio;
        _jobs = jobs;
        _keyframes = keyframes;
        _administrators = administrators;
        _auth = auth;
    }

    /// <summary>EchoText's version and what it can do, for any signed-in user: the app asks it first, and a 404 means no EchoText.</summary>
    /// <returns><c>{"Version", "Capabilities"}</c>.</returns>
    [HttpGet("Info")]
    [Authorize]
    public ActionResult<InfoAnswer> Info() =>
        new InfoAnswer(typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0", Capabilities);

    /// <summary>A video's audio tracks: <c>{"Tracks": [{"Index", "Language", "Title", "Codec", "Channels", "External", "Default", "FileName"}]}</c>.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The tracks, or <c>not-found</c>.</returns>
    [HttpGet("Items/{itemId}/Audio")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<TrackList>> Tracks([FromRoute] string itemId)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return Answer(_audio.List(IdOf(itemId)), StatusCodes.Status200OK);
    }

    /// <summary>
    /// Puts the request's body (<c>application/octet-stream</c>, up to 4 GiB) beside the video as an
    /// audio track, remuxed into <c>.mka</c>: <c>201 {"FileName"}</c>. Refusals: <c>bad-language</c>,
    /// <c>bad-title</c> (400), <c>not-found</c> (404), <c>exists</c>, <c>read-only</c> (409),
    /// <c>too-big</c> (413), <c>not-audio</c> (422).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="language">Three lower-case letters (ISO 639-2).</param>
    /// <param name="title">An optional title: letters, digits, spaces, - and _, 40 at most.</param>
    /// <param name="replace">Whether a file of the same name may be replaced.</param>
    /// <returns>The file's name, or why not.</returns>
    [HttpPost("Items/{itemId}/Audio")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [DisableRequestSizeLimit]
    [StreamedBody]
    public async Task<ActionResult<UploadAnswer>> Upload([FromRoute] string itemId, [FromQuery] string? language, [FromQuery] string? title, [FromQuery] bool replace = false)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var outcome = await _audio.UploadAsync(IdOf(itemId), language, title, replace, Request.ContentLength, Request.Body, HttpContext.RequestAborted).ConfigureAwait(false);
        return Answer(outcome, StatusCodes.Status201Created);
    }

    /// <summary>
    /// Deletes an external audio track's file (204). Refusals: <c>not-found</c> (404),
    /// <c>not-external</c> (the stream isn't a file beside the video) and <c>read-only</c> (409).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The stream's index.</param>
    /// <returns>Nothing, or why not.</returns>
    [HttpDelete("Items/{itemId}/Audio/{index}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> DeleteTrack([FromRoute] string itemId, [FromRoute] string index)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (IndexOf(index) is not { } stream)
        {
            return Refuse(Refusal.NotFound);
        }

        return _audio.Delete(IdOf(itemId), stream) is { } refusal ? Refuse(refusal) : NoContent();
    }

    /// <summary>
    /// Starts an edit of an external audio track into a new file, or in place of it:
    /// <c>202 {"JobId"}</c>. Refusals: <c>bad-edit</c> with its <c>Field</c> (400), <c>not-found</c> (404),
    /// <c>not-external</c>, <c>exists</c>, <c>read-only</c>, <c>busy</c> (409).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The stream's index.</param>
    /// <param name="input">The edit.</param>
    /// <returns>The job, or why not.</returns>
    [HttpPost("Items/{itemId}/Audio/{index}/Edit")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<JobStarted>> Edit([FromRoute] string itemId, [FromRoute] string index, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] EditInput? input)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (IndexOf(index) is not { } stream)
        {
            return Refuse(Refusal.NotFound);
        }

        var edit = ModelState.IsValid ? input : null;
        var outcome = await _audio.StartEditAsync(IdOf(itemId), stream, edit, HttpContext.RequestAborted).ConfigureAwait(false);
        return Answer(outcome, StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// A track's sound, for the app's picture of it: any audio stream Jellyfin lists for the item,
    /// embedded or beside the video, as a WAV (mono, 16-bit little-endian PCM at <c>rate</c>: 8000,
    /// 11025, 16000 or 22050; 8000 when not given), sent as Jellyfin's FFmpeg makes it, its length
    /// unknown in the header. Refusals: <c>bad-rate</c> (400), <c>not-found</c> (404), <c>not-audio</c>
    /// (422, FFmpeg failed before writing anything). If FFmpeg fails midway, the answer is broken
    /// off; if the client goes away, FFmpeg is killed at once.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The stream's index.</param>
    /// <param name="rate">The sample rate.</param>
    /// <returns>The WAV, or why not.</returns>
    [HttpGet("Items/{itemId}/Audio/{index}/Wave")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> Wave([FromRoute] string itemId, [FromRoute] string index, [FromQuery] string? rate)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (WaveRates.Parse(rate) is not { } sampleRate)
        {
            return Refuse(Refusal.BadRate);
        }

        if (IndexOf(index) is not { } stream)
        {
            return Refuse(Refusal.NotFound);
        }

        var refusal = await _audio.StreamWaveAsync(IdOf(itemId), stream, sampleRate, new ResponseTarget(HttpContext), HttpContext.RequestAborted).ConfigureAwait(false);
        return refusal is null ? new EmptyResult() : Refuse(refusal);
    }

    /// <summary>
    /// An edit's job: <c>{"JobId", "ItemId", "State", "Progress", "Error", "FileName"}</c>, while it
    /// runs and for an hour after it ended; <c>not-found</c> otherwise.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <returns>Its status, or <c>not-found</c>.</returns>
    [HttpGet("Jobs/{jobId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<JobStatus>> Job([FromRoute] string jobId)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (_jobs.Find(IdOf(jobId)) is not { } status)
        {
            return Refuse(Refusal.NotFound);
        }

        return status;
    }

    /// <summary>Cancels a running edit (its temporary file goes): 204; one that ended stays as it ended.</summary>
    /// <param name="jobId">The job.</param>
    /// <returns>Nothing, or <c>not-found</c>.</returns>
    [HttpDelete("Jobs/{jobId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> CancelJob([FromRoute] string jobId)
    {
        if (await RefuseUnlessAdministratorAsync().ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return await _jobs.CancelAsync(IdOf(jobId)).ConfigureAwait(false) ? NoContent() : Refuse(Refusal.NotFound);
    }

    /// <summary>
    /// A video's keyframes, for a subtitle editor that snaps line times to scene cuts: <c>200
    /// {"Keyframes", "FrameRate", "DurationMs"}</c> once they are known; <c>202 {"Progress"}</c> with
    /// <c>Retry-After: 2</c> while Jellyfin's ffprobe reads them (the first request starts that, later
    /// ones share it). For any user Jellyfin lets manage subtitles, never an API key (<c>not-admin</c>,
    /// 403). Refusals: <c>not-found</c> (404, also for an item the user may not see), <c>not-video</c>,
    /// <c>not-file</c>, <c>keyframes-failed</c> (422).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="mediaSourceId">One of the item's media sources (another version); the item's own file when left out.</param>
    /// <returns>The keyframes, how far their scan is, or why not.</returns>
    [HttpGet("Items/{itemId}/Keyframes")]
    [Authorize(Policy = Policies.SubtitleManagement)]
    public async Task<ActionResult<KeyframesAnswer>> Keyframes([FromRoute] string itemId, [FromQuery] string? mediaSourceId)
    {
        var caller = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        if (caller.IsApiKey || caller.UserId == Guid.Empty)
        {
            return Refuse(Refusal.NotAdmin);
        }

        var reply = _keyframes.Find(IdOf(itemId), mediaSourceId, caller.UserId);
        if (reply.Refusal is { } refusal)
        {
            return Refuse(refusal);
        }

        if (reply.Keyframes is { } keyframes)
        {
            return keyframes;
        }

        Response.Headers.RetryAfter = KeyframesRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status202Accepted, new ScanProgress(reply.Progress ?? 0));
    }

    /// <summary>The response, as the WAV's target: headers at the first bytes, written as they come.</summary>
    private sealed class ResponseTarget(HttpContext context) : IWaveTarget
    {
        public void Begin()
        {
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "audio/wav";
            context.Response.Headers.CacheControl = "no-store";
        }

        public Task WriteAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken) =>
            context.Response.Body.WriteAsync(chunk, cancellationToken).AsTask();

        public void Break() => context.Abort();
    }

    private static Guid IdOf(string text) => Guid.TryParse(text, out var id) ? id : Guid.Empty;

    private static int? IndexOf(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null;

    /// <summary>
    /// Jellyfin's <c>RequiresElevation</c> lets administrators and API keys through: an API key isn't
    /// an administrator's, so it is refused here, as is anyone whose account isn't one (any more).
    /// </summary>
    private async Task<ObjectResult?> RefuseUnlessAdministratorAsync()
    {
        var caller = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        return caller.IsApiKey || !_administrators.IsAdministrator(caller.UserId) ? Refuse(Refusal.NotAdmin) : null;
    }

    private ActionResult<T> Answer<T>(Outcome<T> outcome, int status)
        where T : class
    {
        if (outcome.Value is { } value)
        {
            return StatusCode(status, value);
        }

        return Refuse(outcome.Refusal!);
    }

    private ObjectResult Refuse(Refusal refusal) => StatusCode(refusal.Status, new RefusalBody(refusal.Error, refusal.Field));
}
