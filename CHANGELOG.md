<!-- EchoText — audio tracks beside the video for Jellyfin -->
# Changelog

EchoText's releases (tags `v<version>`). The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Jellyfin's plugin catalog shows
`changelog` in `build.yaml`.

## [Unreleased]

## [0.2.0] - 2026-12-19

The first release. Licensed under MIT (`LICENSE`). Needs Jellyfin 10.11 or newer.

### Added
- **Upload an audio track** beside a video (`POST /EchoText/Items/{itemId}/Audio`, up to 4 GiB):
  remuxed, never re-encoded, into `<video>.<language>[.<title>].mka`. Administrators only.
- **Delete an external audio track** (`DELETE /EchoText/Items/{itemId}/Audio/{index}`): only a
  file Jellyfin lists for the item, beside the video. Administrators only.
- **Edit an external audio track** (`POST /EchoText/Items/{itemId}/Audio/{index}/Edit`): cuts,
  silences, tempo, offset and gain, run as a background job, into a new file or in place of the
  old one. Administrators only.
- **A track's sound as WAV** (`GET /EchoText/Items/{itemId}/Audio/{index}/Wave`), for drawing it.
  Administrators only.
- **A video's keyframes** (`GET /EchoText/Items/{itemId}/Keyframes`), read by Jellyfin's ffprobe
  and cached, so a subtitle editor can snap times to scene cuts. For users who may manage
  subtitles.
- `GET /EchoText/Items/{itemId}/Audio` lists an item's audio tracks; `GET /EchoText/Info` gives the
  version and what the plugin can do.

### Security
- Every route but `Info` and the keyframes is for administrators only; the keyframes are for users
  who may manage subtitles, and only for items they may see. API keys are refused.
- Files are written and deleted only in the video's own folder, under names EchoText makes; a path
  from a request is never used.
- FFmpeg and ffprobe are Jellyfin's own, run without a shell, with a timeout, and read their input
  only as a local file. Temporary files are always deleted, and what a crash left behind goes at
  the next start.
- Limits on what can pile up: two uploads, two edits and four WAVs at once, four keyframe scans
  running or waiting, and an upload only with room for it in the data folder (`busy`,
  `no-space`).
