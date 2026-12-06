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

It was made for KasuVideo, a web frontend for Jellyfin; any client can call its routes. It has no
page in Jellyfin's dashboard and no settings.

Not affiliated with or endorsed by the Jellyfin project.

**License:** to be decided. There is no LICENSE file yet: until the owner picks one, no license is granted.

## Requirements and installing

Jellyfin 10.11 or newer (checked on 10.11.11 and 12.1.0). Built with the .NET 9 SDK:

```bash
dotnet build -c Release
```

Copy `bin/Release/net9.0/Jellyfin.Plugin.EchoText.dll` into a folder of its own in the server's
plugins folder, `plugins/EchoText_0.1.0.0/` (in the official Docker image,
`/config/plugins/EchoText_0.1.0.0/`), and restart Jellyfin. Its dashboard lists "EchoText 0.1.0.0"
under plugins. EchoText needs the media folders to be writable by Jellyfin for uploads, deletes
and edits; a read-only folder is refused, never half-written.

## Routes

All under the server's base URL, prefix `/EchoText`. JSON is PascalCase; a value that is null is
left out; ids are as Jellyfin writes them (32 hex digits, no dashes).

**Who:** `GET Info` needs a signed-in user. Every other route needs Jellyfin's `RequiresElevation`
policy and then a **user** who is an administrator: an API key passes Jellyfin's policy but is
refused here (`403 {"Error":"not-admin"}`), as is an account that isn't an administrator (Jellyfin
itself answers it `403` with no body). The token can be sent the usual ways, including the `ApiKey`
query parameter (`?ApiKey=<the user's access token>`), which a browser `fetch` of a WAV needs.

**Tracks are named by their index**, as Jellyfin lists the item's streams. Jellyfin renumbers
them when it reads the folder again, which EchoText has it do after every change (12.1 and 10.11
list external files first, by name, then the video's own streams). **Read `GET …/Audio` again after
every change before using an index**: an index read before a change may name another track after it.

| Route | What |
| --- | --- |
| `GET Info` | `{"Version":"0.1.0.0","Capabilities":["audioUpload","audioDelete","audioEdit","audioWave"]}` |
| `GET Items/{itemId}/Audio` | The item's audio tracks (below) |
| `POST Items/{itemId}/Audio?language=spa&title=Latino&replace=false` | Upload (below): `201 {"FileName":"…"}` |
| `DELETE Items/{itemId}/Audio/{index}` | Delete an external track's file: `204` |
| `POST Items/{itemId}/Audio/{index}/Edit` | Start an edit (below): `202 {"JobId":"…"}` |
| `GET Jobs/{jobId}` | An edit's job (below) |
| `DELETE Jobs/{jobId}` | Cancel a running edit: `204` (one that ended stays as it ended) |
| `GET Items/{itemId}/Audio/{index}/Wave?rate=8000` | A track's sound as WAV (below) |

### Refusals

Every refusal answers `{"Error": code}`, and for `bad-edit`, `{"Error":"bad-edit","Field": name}`
(the JSON field that is wrong; left out when the body isn't an edit at all).

| Status | Code | When |
| --- | --- | --- |
| 400 | `bad-language` | The language isn't three lower-case letters (`^[a-z]{3}$`) |
| 400 | `bad-title` | The title has a character other than letters, digits 0–9, spaces, `-` and `_`, is over 40 characters, or makes a name over 255 bytes |
| 400 | `bad-edit` | An edit out of its limits; `Field` says which |
| 400 | `bad-rate` | A WAV rate other than 8000, 11025, 16000, 22050 |
| 403 | `not-admin` | Not an administrator's user (an API key, for one) |
| 404 | `not-found` | No such item; not a single video file inside a library; no such audio stream; no such job |
| 409 | `exists` | A file of that name is there, and the request doesn't replace it |
| 409 | `read-only` | EchoText can't write (or delete) in the video's folder |
| 409 | `not-external` | The stream isn't a file directly beside the video |
| 409 | `busy` | An edit of this item is running, or two edits are running on the server |
| 413 | `too-big` | An upload over 4 GiB |
| 422 | `not-audio` | FFmpeg can't remux the upload as audio (an empty one included), or fails before writing a track's WAV |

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

## Rules EchoText keeps

- Administrators only (above), every route but `Info`.
- Only items Jellyfin knows that are a single video file (not a disc folder, a placeholder or a
  `.strm` link) **inside one of the server's libraries**.
- Never a path from a request: only an item id, a stream index, and a language and title that
  become parts of a name EchoText makes.
- Writes and deletes only in the folder of the item's own video file; the full paths are compared,
  so nothing can climb out of it, and the video itself is never touched.
- Never over a file without being asked (`replace`/`Replace`); only an external audio file
  Jellyfin lists for the item, directly beside the video, is ever deleted.
- FFmpeg and ffprobe are Jellyfin's own (its media encoder's paths), run as child processes with
  an argument list (never a shell), standard input closed, a timeout (30 minutes; one for ffprobe),
  and cancellation that kills the process tree.
- Temporary files always go: uploads in the plugin's data folder (`uploads/`), FFmpeg's output
  beside the video until it is put in place. Each temporary file beside a video is noted in a
  journal (`pending/`) until it is gone; at startup EchoText deletes what a crash left (only
  `.echotext-<32 hex>.tmp` files the journal names, and leftover uploads). When the server stops,
  running edits are cancelled.
- After every change, Jellyfin is asked to refresh the item (metadata kept, pictures only checked),
  which finds the files beside the video again.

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
`.csproj`'s `<Version>`, `build.yaml`'s `version`, this README's install path (`EchoText_0.1.0.0`),
and a `CHANGELOG.md` section (`[Unreleased]` until the first release).
