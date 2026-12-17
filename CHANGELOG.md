<!-- EchoText — audio tracks beside the video for Jellyfin -->
# Changelog

EchoText's releases (tags `v<version>`). The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Jellyfin's plugin catalog shows
`changelog` in `build.yaml`.

## [Unreleased]

Nothing is released yet. Version 0.2.0 adds the keyframes; the rest came with 0.1.0.

Licensed under MIT (`LICENSE`).

### Added
- **A video's keyframes** (`GET /EchoText/Items/{itemId}/Keyframes`, 0.2.0), for a subtitle editor
  that snaps line times to scene cuts: the keyframes of the first video stream in milliseconds from
  the start of the file's timeline, its frame rate and the file's length. Read by Jellyfin's ffprobe
  in the background (`202` with its progress and `Retry-After: 2` meanwhile), one scan at a time on
  the server, 15 minutes at most; requests for one file share its scan. Kept in Jellyfin's cache
  folder for the file as it was, and read again when it changes; a failure is answered for 10
  minutes (`422 keyframes-failed`), then tried again. `GET /EchoText/Info` adds the capability
  `keyframes`.
- **Upload an audio track beside a video** (`POST /EchoText/Items/{itemId}/Audio`): the body,
  up to 4 GiB, copied to the plugin's data folder as it arrives, remuxed (never re-encoded) by
  Jellyfin's FFmpeg into `<video>.<language>[.<title>].mka`, never over a file unless asked.
- **Delete an external audio track** (`DELETE /EchoText/Items/{itemId}/Audio/{index}`): only a file
  Jellyfin lists for the item, directly beside the video.
- **Edit an external audio track** (`POST /EchoText/Items/{itemId}/Audio/{index}/Edit`): cuts,
  silences, tempo, offset and gain, in that order, into a new file or in place of the edited one;
  encoded in the original's codec when FFmpeg can, else AAC. Runs as a job (`GET`/`DELETE
  /EchoText/Jobs/{jobId}`): one per item, two on the server, kept an hour after it ends, 30 minutes
  at most.
- **A track's sound as WAV** (`GET /EchoText/Items/{itemId}/Audio/{index}/Wave?rate=8000`): any
  audio stream of the item, embedded or external, mono 16-bit PCM at 8000 to 22050 Hz, streamed as
  FFmpeg makes it; FFmpeg is killed when the client goes away.
- `GET /EchoText/Items/{itemId}/Audio` lists the item's audio tracks; `GET /EchoText/Info` gives the
  version and the capabilities `audioUpload`, `audioDelete`, `audioEdit`, `audioWave`.

### Security
- The keyframes route is for any user Jellyfin lets manage subtitles (its `SubtitleManagement`
  policy), only for items that user may see (others are `404`), and only reads; API keys are refused.
- Every other route but `Info` is for administrators' users only; API keys are refused.
- Only video files inside the server's libraries; files are written and deleted only in the video's
  own folder, under names EchoText makes; never a path from a request.
- FFmpeg and ffprobe are Jellyfin's own, run with an argument list (no shell), a timeout and
  cancellation. Temporary files are deleted in every case, and what a crash left is deleted at the
  next start.
