<!-- EchoText — audio tracks beside the video for Jellyfin -->
# EchoText

A Jellyfin server plugin for audio tracks beside the video. Jellyfin plays an audio track that
sits next to a video as a file of its own (`Movie.spa.Latino.mka` beside `Movie.mkv`, as its
documentation on external audio tracks describes), but its API can't upload one, remove one or
fix one. EchoText adds that, for administrators:

- **upload** an audio file beside a video, remuxed (copied, never re-encoded) into Matroska audio;
- **delete** an external audio track;
- **edit** one into a new file, or in its place: cut stretches out, insert silences, change its
  tempo, shift it in time, change its volume, with Jellyfin's own FFmpeg;
- **give a track's sound** as low-rate WAV, for an editor's picture of it.

And, for any user who may manage subtitles, it gives **a video's keyframes**, read by Jellyfin's
ffprobe and kept, for a subtitle editor that snaps line times to scene cuts.

It was made for KasuVideo, a web frontend for Jellyfin; any client can call its routes. It has no
page in Jellyfin's dashboard and no settings.

Not affiliated with or endorsed by the Jellyfin project.

**License:** [MIT](LICENSE).

## Requirements and installing

Jellyfin 10.11 or newer (checked on 10.11.11 and 12.1.0). EchoText needs the media folders to be
writable by Jellyfin for uploads, deletes and edits; a read-only folder is refused, never
half-written.

### From its plugin repository

EchoText is published as a Jellyfin plugin repository. On the server: Dashboard › Plugins ›
Repositories › add

```
https://waterbluenewworld.github.io/EchoText/manifest.json
```

then install "EchoText" from the Catalog and restart the server. Servers with it installed are
offered each new version.

### By hand

Build it with the .NET 9 SDK:

```bash
dotnet build -c Release
```

Copy `bin/Release/net9.0/Jellyfin.Plugin.EchoText.dll` into a folder of its own in the server's
plugins folder, `plugins/EchoText_0.2.0.0/` (in the official Docker image,
`/config/plugins/EchoText_0.2.0.0/`), and restart Jellyfin. Its dashboard lists "EchoText 0.2.0.0"
under plugins.

## Routes

All under the server's base URL, prefix `/EchoText`. JSON is PascalCase; a value that is null is
left out (except in the keyframes' answer); ids are as Jellyfin writes them (32 hex digits, no dashes).

**Who:**

- `GET Info`: any signed-in user.
- `GET Items/{itemId}/Keyframes`: a **user** Jellyfin lets manage subtitles (its `SubtitleManagement`
  policy, the account's "Allow subtitle management"; an administrator needs it too, as for
  Jellyfin's own subtitle routes). Only for items that user may see (their libraries, parental
  controls): one they may not is `404 not-found`, like one that isn't there.
- Every other route: Jellyfin's `RequiresElevation` policy, and then a **user** who is an administrator.

An API key passes Jellyfin's policies but is refused here, on every route but `Info`
(`403 {"Error":"not-admin"}`). So is an account that isn't an administrator, on the administrators'
routes. Jellyfin itself answers `403` with no body to a user its policy refuses: one who isn't an
administrator, or one who may not manage subtitles. The token can be sent the usual ways. Send it
in the header where you can: the `ApiKey` query parameter (`?ApiKey=<the user's access token>`)
works too, for an `<audio>` element playing a WAV, which can't send a header, but a URL with a
token in it ends up in proxies' and servers' access logs.

**Tracks are named by their index**, as Jellyfin lists the item's streams. Jellyfin renumbers
them when it reads the folder again, which EchoText has it do after every change (12.1 and 10.11
list external files first, by name, then the video's own streams). **Read `GET …/Audio` again after
every change before using an index**: an index read before a change may name another track after it.

| Route | What |
| --- | --- |
| `GET Info` | `{"Version":"0.2.0.0","Capabilities":["audioUpload","audioDelete","audioEdit","audioWave","keyframes"]}` |
| `GET Items/{itemId}/Audio` | The item's audio tracks (below) |
| `POST Items/{itemId}/Audio?language=spa&title=Latino&replace=false` | Upload (below): `201 {"FileName":"…"}` |
| `DELETE Items/{itemId}/Audio/{index}` | Delete an external track's file: `204` |
| `POST Items/{itemId}/Audio/{index}/Edit` | Start an edit (below): `202 {"JobId":"…"}` |
| `GET Jobs/{jobId}` | An edit's job (below) |
| `DELETE Jobs/{jobId}` | Cancel a running edit: `204` (one that ended stays as it ended) |
| `GET Items/{itemId}/Audio/{index}/Wave?rate=8000` | A track's sound as WAV (below) |
| `GET Items/{itemId}/Keyframes?mediaSourceId=…` | A video's keyframes (below): `200`, or `202` while they are read |

### Refusals

Every refusal answers `{"Error": code}`, and for `bad-edit`, `{"Error":"bad-edit","Field": name}`
(the JSON field that is wrong; left out when the body isn't an edit at all).

| Status | Code | When |
| --- | --- | --- |
| 400 | `bad-language` | The language isn't three lower-case letters (`^[a-z]{3}$`) |
| 400 | `bad-title` | The title has a character other than letters, digits 0–9, spaces, `-` and `_`, is over 40 characters, or makes a name over 255 bytes |
| 400 | `bad-edit` | An edit out of its limits; `Field` says which |
| 400 | `bad-rate` | A WAV rate other than 8000, 11025, 16000, 22050 |
| 403 | `not-admin` | Not an administrator's user (an API key, for one); on `Keyframes`, an API key |
| 404 | `not-found` | No such item; not a single video file inside a library; no such audio stream; no such job; on `Keyframes`, also an item the user may not see, or a `mediaSourceId` the item doesn't have |
| 409 | `exists` | A file of that name is there, and the request doesn't replace it |
| 409 | `read-only` | EchoText can't write (or delete) in the video's folder |
| 409 | `not-external` | The stream isn't a file directly beside the video |
| 409 | `busy` | An edit, upload or delete of this item while an edit or an upload of it runs; an edit while two run on the server, an upload while two run, a WAV while four stream; a keyframe scan while four run or wait on the server |
| 413 | `too-big` | An upload over 4 GiB |
| 507 | `no-space` | An upload the plugin's data folder hasn't room for: its `Content-Length` and 512 MiB more must be free there (without a length, 512 MiB) |
| 422 | `not-audio` | FFmpeg can't remux the upload as audio (an empty one included), or fails before writing a track's WAV |
| 422 | `not-video` | `Keyframes` of an item that isn't a video, or of a file without a video stream |
| 422 | `not-file` | `Keyframes` of a video that isn't a plain local file inside a library: a `.strm` link, a disc folder, a placeholder, a file that is gone |
| 422 | `keyframes-failed` | ffprobe couldn't read the keyframes, or took over 15 minutes; answered for 10 minutes, then tried again |

### `GET Items/{itemId}/Audio`

```json
{"Tracks":[
  {"Index":0,"Language":"spa","Title":"Latino","Codec":"aac","Channels":6,"External":true,"Default":false,"FileName":"Movie.spa.Latino.mka"},
  {"Index":2,"Language":"eng","Codec":"eac3","Channels":6,"External":false,"Default":true}
]}
```

Every audio stream Jellyfin lists for the item's own media source. `FileName` is only for external
tracks, and is a name, never a path. `Language`, `Title`, `Codec`, `Channels` are left out when
Jellyfin doesn't know them.

### Uploading: `POST Items/{itemId}/Audio`

The file is the request's body (`application/octet-stream`; any content type works, a form's
included, and the body is never read as a form), up to 4 GiB. Query: `language` (required, three
lower-case letters, ISO 639-2), `title` (optional), `replace` (default `false`).

1. The body is copied to a temporary file in the plugin's data folder as it arrives (never held in
   memory), and refused past 4 GiB (`413`; also at once when `Content-Length` says so).
2. Jellyfin's FFmpeg remuxes its first audio stream, **always into `.mka`**, copied (`-c copy`),
   whatever was uploaded (raw `.aac`, `.ac3`, `.m4a`, `.mka`, `.flac`, `.opus`, `.mp3`, `.wav`…), with
   the language and title as tags. A raw `.aac` beside the video makes Jellyfin's FFmpeg fail
   ("Malformed AAC bitstream") when it is copied into fMP4 HLS; the same audio in `.mka` doesn't.
   If FFmpeg can't, `422 not-audio`.
3. The result goes beside the video as
   `<video file name without extension>.<language>[.<title>].mka`, for example
   `Severance.S01E01.Good.News.About.Hell.1080p.ATVP.WEB-DL.DDP5.1.Atmos.H.264-mkvCinemas.spa.Latino.mka`.
   Never over a file of that name unless `replace=true` (`409 exists`).
4. Jellyfin is asked to refresh the item, so the new track shows in its streams (and in `GET …/Audio`).

Answer: `201 {"FileName":"Movie.spa.Latino.mka"}`. The new track's index isn't known until Jellyfin
has refreshed the item, so `Index` is left out; read `GET …/Audio`.

### Deleting: `DELETE Items/{itemId}/Audio/{index}`

Only a stream Jellyfin lists for the item that is an external file **directly in the video's
folder** (`409 not-external` for an embedded track, or a file elsewhere). `204`; Jellyfin is asked
to refresh the item.

### Editing: `POST Items/{itemId}/Audio/{index}/Edit`

```json
{"OffsetMs":-1200,"Tempo":1.0,"GainDb":0,
 "Cuts":[{"StartMs":0,"EndMs":5000}],
 "Silences":[{"AtMs":60000,"LengthMs":800}],
 "Replace":false,"Title":"Latino fixed"}
```

Every field is optional (`Tempo` defaults to 1). Only an external track directly beside the video
can be edited. The steps, in this order:

| Step | Field | Limits | FFmpeg |
| --- | --- | --- | --- |
| Cuts: remove stretches of the track | `Cuts` | at most 50; `0 ≤ StartMs < EndMs`; not overlapping (touching is fine); starting inside the track, ending by its end (an end up to 2 s past it is taken as the end); not everything | the stretches kept, `atrim` each, joined with `concat` |
| Silences: insert silence | `Silences` | at most 50; `AtMs` a point of the track **once cut**, inside it (up to 2 s past its end is the end); no two at one point; `LengthMs` 1–600000 | `apad` after the stretch before each point, `adelay` for one at 0 (silence in the track's own format) |
| Tempo, pitch kept | `Tempo` | 0.5–2.0 (23.976/25 = 0.95904 undoes a PAL speed-up) | `atempo`, chained in steps within 0.5–2 |
| Offset | `OffsetMs` | −600000–600000 | later: `adelay`; earlier: `atrim` of the start |
| Gain | `GainDb` | −30–30 | `volume` |

The result must last more than nothing (else `bad-edit` on `OffsetMs`). The track's length is
ffprobe's (Jellyfin's ffprobe), or the video's when ffprobe can't tell; without either, only the
ranges are checked.

The result is encoded in the original's codec when FFmpeg can (AAC, AC-3 and E-AC-3 up to 5.1,
Opus with libopus, FLAC), otherwise AAC, with the same channels, and written as Matroska audio.
Bit rates: AAC 96 kb/s a channel; AC-3 and E-AC-3 128 kb/s a channel, at most 640; Opus 64 kb/s a
channel; FLAC lossless.

Where it goes:

- `Replace:false` (the default): a new file, `<video>.<language>.<Title>.mka`. `Title` is required
  and must give a name other than the edited file's (`bad-edit` on `Title`); a file of that name
  already there is `409 exists`. The language is the track's.
- `Replace:true`: the edited file is replaced. Without `Title` its name stays, with `.mka` (an
  edited `Movie.spa.aac` becomes `Movie.spa.mka`, and the `.aac` goes); with `Title` it is renamed to
  `<video>.<language>.<Title>.mka`. Never over a third file (`409 exists`).

FFmpeg writes a temporary file beside the video, `.echotext-<32 hex>.tmp` (hidden); when it is done,
the temporary file is moved into place (a rename: a replaced file is swapped, never half-written)
and Jellyfin is asked to refresh the item. Creating the temporary file is also how a read-only folder
is found (`409 read-only`), before anything starts.

Answer: `202 {"JobId":"3f1c0c6e9b9b4c4f8f5e0a7d2b1c4e5f"}`.

### Jobs: `GET Jobs/{jobId}`, `DELETE Jobs/{jobId}`

```json
{"JobId":"3f1c…","ItemId":"53fe…","State":"running","Progress":0.42,"FileName":"Movie.spa.Latino fixed.mka"}
{"JobId":"3f1c…","ItemId":"53fe…","State":"failed","Progress":0.276,"Error":"cancelled","FileName":"Movie.spa.Latino fixed.mka"}
```

`State` is `running`, `done` or `failed`. `Progress` goes from 0 to 1, from FFmpeg's
`-progress pipe:1` against the length the result will have (0 while that isn't known; 1 once done).
`Error` (left out unless failed): `ffmpeg-failed` (FFmpeg failed, or its result couldn't be put in
place; the server's log says which), `timeout` (over 30 minutes), `cancelled`. `FileName` is the
file the job writes.

Jobs are kept in memory, for an hour after they end; a restart forgets them. One edit at a time per
item and at most two running on the server (`409 busy`; nothing waits in a queue). `DELETE` cancels
a running edit and waits for it to stop, which deletes its temporary file; it answers `204`, also
for a job that had already ended (left as it ended), and `404` for no such job.

### A track's sound: `GET Items/{itemId}/Audio/{index}/Wave?rate=8000`

Any audio stream Jellyfin lists for the item, embedded or external, as a WAV: mono, 16-bit
little-endian PCM, at `rate` (8000, 11025, 16000 or 22050; 8000 when left out; anything else
`400 bad-rate`). `Content-Type: audio/wav`. It exists because Jellyfin's own
`GET /Audio/{id}/stream.wav` was found, on 12.1, to give the video's own track whatever
`audioStreamIndex` names when that track is a file beside the video.

- An embedded track is read from the video file as its Nth audio stream (`-map 0:a:N`, N counted
  among the item's embedded audio streams in Jellyfin's order); an external one from the file
  Jellyfin lists, when it is inside a library (never a path from the request).
- FFmpeg's output (`-vn -sn -dn -ac 1 -ar <rate> -c:a pcm_s16le -f wav pipe:1`, without metadata) is
  sent as it comes, never held whole. The header is 44 bytes, `RIFF`, `fmt `, then `data`, and gives
  no length (FFmpeg writes it before it knows): read it up to `data`, then take samples as they come.
- The answer starts with FFmpeg's first bytes. If FFmpeg fails before any, `422 not-audio`; if it
  fails midway, the connection is broken off. When the client goes away, FFmpeg is killed at once.
  The longest it may run is 30 minutes, as for edits.

### Keyframes: `GET Items/{itemId}/Keyframes`

For a subtitle editor that snaps line times to scene cuts. Query: `mediaSourceId` (optional), one of
the media sources Jellyfin offers for the item (another version of it); the item's own file when left
out.

```json
{"Keyframes":[0,2002,4504,9009],"FrameRate":23.976023976023978,"DurationMs":1420044}
```

- `Keyframes`: when each keyframe of the file's first video stream is shown, in whole milliseconds
  (rounded down) from the start of the file's own timeline. The container's start time is taken off,
  so a `.ts` that starts at 1.4 s gives 0 for its first keyframe; one before the start counts as 0.
  Ascending, each once.
- `FrameRate`: the video stream's frame rate, ffprobe's `r_frame_rate` worked out (24000/1001 gives
  23.976…); `null` when unknown.
- `DurationMs`: the file's length (the container's, else the video stream's); `null` when unknown.

Unlike EchoText's other answers, `FrameRate` and `DurationMs` are always there, `null` when unknown.

While the keyframes are read: `202 {"Progress":0.42}` with `Retry-After: 2`. `Progress` goes from 0
to 1: 0 while the scan waits its turn or the file's length is unknown, at most 0.99 until it is done.
Ask again after `Retry-After`.

1. The first request for a file starts its scan in the background. Later requests for it share that
   scan; a second one never starts. One scan runs at a time on the server; the others wait their turn.
2. Jellyfin's ffprobe first gives the first video stream's frame rate and the container's start time
   and length (`-v error -select_streams v:0 -show_entries stream=r_frame_rate,duration:format=start_time,duration -of json`).
   No video stream: `422 not-video`.
3. Then ffprobe reads every packet of that stream
   (`-v error -select_streams v:0 -show_entries packet=pts_time,flags -of csv=p=0`), line by line as
   it comes. A packet with `K` in its flags is a keyframe; a line without a time (`N/A`) is skipped.
   `Progress` is the latest packet's time against the file's length. The scan may take 15 minutes at
   most; otherwise only the server stopping cancels it (and then nothing is kept from it).
4. What it finds is kept in Jellyfin's cache folder, `<cache>/echotext/keyframes/<item id>.json`,
   with the file's path, size and last change and a format version; the last 32 are kept in memory
   too. It is used only while the file's path, size and last change still match: a changed or
   replaced file is read again. If Jellyfin's cache cleanup deletes the files, they are read again.
5. A scan that fails (ffprobe failed, or took over 15 minutes) answers `422 keyframes-failed` for 10
   minutes, so the app stops asking. The first request after that tries again (at once, if the file
   changed). A failure is kept in memory only; a restart forgets it.

## Rules EchoText keeps

- Administrators only (above), every route but `Info` and `Keyframes`. `Keyframes` is for users who
  may manage subtitles, only for items they may see, and only reads.
- Only items Jellyfin knows that are a single video file (not a disc folder, a placeholder or a
  `.strm` link) **inside one of the server's libraries**.
- Never a path from a request: only an item id, a stream index, and a language and title that
  become parts of a name EchoText makes.
- Writes and deletes only in the folder of the item's own video file; the full paths are compared,
  so nothing can climb out of it, and the video itself is never touched.
- Never over a file without being asked (`replace`/`Replace`); only an external audio file
  Jellyfin lists for the item, directly beside the video, is ever deleted.
- FFmpeg and ffprobe are Jellyfin's own (its media encoder's paths), run as child processes with
  an argument list (never a shell), standard input closed, a timeout (30 minutes; one for ffprobe;
  15 for a keyframe scan),
  and cancellation that kills the process tree. They read their input only as a local file
  (`-protocol_whitelist file`), so an upload that is really a playlist or a DASH manifest can't
  make them fetch other addresses.
- Nothing piles up: two uploads, two edits and four WAVs at once on the server, and four keyframe
  scans running or waiting; an item's uploads, deletes and edits never run at the same time; an upload
  needs its size and 512 MiB more free in the plugin's data folder (often Jellyfin's config
  folder, beside its database). Past these, `busy` or `no-space`.
- Temporary files always go: uploads in the plugin's data folder (`uploads/`), FFmpeg's output
  beside the video until it is put in place. Each temporary file beside a video is noted in a
  journal (`pending/`) until it is gone; at startup EchoText deletes what a crash left (only
  `.echotext-<32 hex>.tmp` files the journal names, and leftover uploads). When the server stops,
  running edits are cancelled.
- After every change, Jellyfin is asked to refresh the item (metadata kept, pictures only checked),
  which finds the files beside the video again.
- Keyframes are kept in Jellyfin's cache folder (`echotext/keyframes/`), never beside the video.
- **What EchoText trusts:** the media folders themselves. Paths are compared by name, not with
  symbolic links resolved, and FFmpeg opens the temporary file beside the video by name. So a
  person who can write into a media folder (a shared folder, a download client) could aim a link
  there at another file Jellyfin may write. Keep the media folders writable only by Jellyfin and
  the people you would let manage the server.

## Checked on a real server

On throwaway Docker servers (official images 12.1 and 10.11.11, a film with an embedded English
track at 440 Hz and an external Spanish `.spa.mka` at 660 Hz delayed 1.2 s): the plugin loads; the
admin rules (a member's token `403`, an API key `403 not-admin`, a user's token in `?ApiKey=` accepted);
uploads of raw AAC and AC-3 5.1 remuxed into `.mka` with the codec kept, and listed after the refresh;
every upload refusal; edits (the 1.2 s undone, every step at once, in place, renamed); edit refusals;
`busy`; cancelling a running edit (no file left, no FFmpeg left); a hard kill mid-edit (the temporary
file deleted at the next start) and a graceful stop mid-edit (deleted at the stop); deletes and their
refusals; WAVs of both tracks (660 Hz from 1.2 s, 440 Hz from 0), a 25-minute one streamed, and FFmpeg
killed when the client went away.

The keyframes route (0.2.0), on a Jellyfin 12.1.0 test server: a 2-minute film at 25 fps gave its
12 keyframes, one every 10 s, after the background scan; a member who may not manage subtitles
gets `403`, for the keyframes and for the audio routes.

## Development

```bash
dotnet build -c Release -warnaserror
dotnet test tests/Jellyfin.Plugin.EchoText.Tests -c Release
bash scripts/check-version.sh
```

Warnings are errors; every public type and member has an XML doc comment; `.editorconfig`'s style
rules apply to the build. The tests (xUnit) run without Jellyfin or FFmpeg: fakes stand in for the
libraries and the process runner, a temporary folder for a library, and read-only folders are made
so for real (a deny rule on Windows, no write permission elsewhere). The process runner's own tests
run real programs (git, and ping or sleep). CI (`.github/workflows/ci.yml`) runs the three steps
above on pushes to `main`.

The version is in four places that must agree (`scripts/check-version.sh` checks them): the
`.csproj`'s `<Version>`, `build.yaml`'s `version`, this README's install path (`EchoText_0.2.0.0`),
and a `CHANGELOG.md` section (`[Unreleased]` until the first release).
