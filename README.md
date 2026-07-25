# Grandpa Spotify

A minimal Spotify "now playing" integration for [Streamer.bot](https://streamer.bot).

Announces the current track in Twitch chat when it changes, and answers a `!song`
command on demand. Song and artist only — no overlays, no song requests, no
playback control, no DLLs.

## Status

**Design complete. Implementation pending.**

The design is at
[`docs/superpowers/specs/2026-07-25-spotify-now-playing-design.md`](docs/superpowers/specs/2026-07-25-spotify-now-playing-design.md).

Planned shape: two C# files (~230 lines total), three Streamer.bot actions, one
OAuth scope, four persisted globals.

## Why this exists

Two earlier community integrations are kept in [`Examples/`](Examples/) as
reference material:

| File | What it is |
| --- | --- |
| `SpotifyExample_v1` | One-time OAuth setup action |
| `SpotifyAutoRunner_v1` | Polling engine — 1s interval, 15+ globals |
| `SpotifyControls_v1` | 1,217 lines of song requests, playlists, volume, queue |
| `SpotifyExample_v2` | Reflection shim over a closed-source DLL |
| `StreamerBotBaseExample` | Empty `CPHInline` skeleton |

Both do far more than displaying a song title requires, and both stopped working.
The v1 polling loop exits permanently the moment Spotify closes, never recovers
from an expired access token, and throws on the `204 No Content` that Spotify
returns when nothing is playing. v2 depends on `MustachedManiacUI.dll`, which has
to be downloaded separately.

These files are third-party work by Mustached_Maniac, retained here for reference
only.

## Requirements

- Streamer.bot
- A Spotify **Premium** account — required for Development Mode client IDs as of
  11 February 2026 (9 March 2026 for pre-existing apps)
- A Spotify app registered at
  [developer.spotify.com/dashboard](https://developer.spotify.com/dashboard),
  with a loopback redirect URI

## Setup

Setup instructions will be written here once the implementation lands. The design
document covers the intended flow in the meantime.

---

## Support

☕ [Buy me a coffee on Ko-fi](http://ko-fi.com/ktulue)

Created by Ktulue | The Water Father 🌊
