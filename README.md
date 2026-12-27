# Grandpa Spotify

A minimal Spotify "now playing" integration for [Streamer.bot](https://streamer.bot).

Announces the current track in Twitch chat when it changes, answers a `!song`
command on demand, and writes the current track to a text file for an OBS Text
source. Song and artist only. No song requests, no playback control, no DLLs.

## Status

**Working.** Verified end to end on Streamer.bot 1.0.4 and OBS 32.2.2: the poller
starts by itself on launch, track changes reach chat and OBS, and `!song` answers.

## Why this exists

This replaces two earlier community integrations, kept in [`Examples/`](Examples/)
as reference material:

| File | What it is |
| --- | --- |
| `SpotifyExample_v1` | One-time OAuth setup action |
| `SpotifyAutoRunner_v1` | Polling engine: 1s interval, 15+ globals |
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

- Streamer.bot (built and tested on 1.0.4)
- A Spotify **Premium** account, required for Development Mode client IDs as of
  11 February 2026 (9 March 2026 for pre-existing apps)
- A Spotify app registered at
  [developer.spotify.com/dashboard](https://developer.spotify.com/dashboard),
  with a loopback redirect URI
- OBS, optional, only for the on-screen display

## Setup

### 1. Register a Spotify app

At [developer.spotify.com/dashboard](https://developer.spotify.com/dashboard),
on a **Premium** account:

- Redirect URI: `http://127.0.0.1:8975/callback/`, exactly, trailing slash
  included. `localhost` is no longer accepted by Spotify.
- Select **Web API**
- Copy the Client ID and Client Secret

### 2. Create three Streamer.bot actions

**`_SpotifySetup_`**, no trigger, run once by hand:

1. Set Argument `spotifyClientId` to your Client ID
2. Set Argument `spotifyClientSecret` to your Client Secret
3. Execute C# Code: paste [`src/SpotifySetup.cs`](src/SpotifySetup.cs)

**`_SpotifyNowPlaying_`**, trigger: **Core → Streamer.bot Started**:

1. Execute C# Code: paste [`src/SpotifyNowPlaying.cs`](src/SpotifyNowPlaying.cs),
   **set the Name field to `SpotifyNowPlaying`**, and tick **Precompile**

The Name is required. Without it the code block does not appear in the Execute
C# Method dropdown below. Precompile makes `Init()` run at startup, which logs
whether setup has been completed.

`Execute()` starts a background poll timer and returns at once, so the action
finishes immediately and never holds up shutdown. Running it again while the
timer is active does nothing beyond logging `Poller already running.`

**`_SpotifySongCommand_`**, trigger: Twitch command `!song`:

1. Execute C# Method: code block `SpotifyNowPlaying`, method `CurrentSong`
2. Send Message: `%currentSongDisplay%`

### 3. Authorize

Run `_SpotifySetup_` once and approve the request in the browser tab it opens,
within 2 minutes. The refresh token is stored, and setup never needs running
again unless you revoke access.

An action with no trigger has no right-click **Test** option. Either give it a
temporary hotkey trigger, or, with Streamer.bot's WebSocket server running, send:

```json
{"request": "DoAction", "id": "setup", "action": {"name": "_SpotifySetup_"}, "args": {}}
```

to `ws://127.0.0.1:8080/`. The poller notices the new credentials on its next
poll; no restart is needed.

### 4. Show it in OBS (optional)

By default the poller writes the current track to
`GrandpaSpotify\NowPlaying.txt` inside the Streamer.bot folder. To put it
elsewhere, add a Set Argument sub-action to `_SpotifyNowPlaying_`, *before* the
C# step, setting `obsNowPlayingPath` to the full file path. The path in use is
logged on startup in the `Poller started.` line.

In OBS, add a **Text (GDI+)** source, tick **Read from file**, and select that
file.

The file is written only when the track changes, swapped in whole so OBS never
reads a half-written line, and blanked when nothing is playing or the poller
stops. A file was chosen over the OBS websocket so the display survives OBS
restarts and websocket drops.

## What it stores

| Global | Persisted | Written by | Purpose |
| --- | --- | --- | --- |
| `gsClientId` | yes | Setup | Spotify app Client ID |
| `gsClientSecret` | yes | Setup | Spotify app Client Secret |
| `gsRefreshToken` | yes | Setup, poller | Refresh token, updated if Spotify rotates it |
| `gsCurrentSong` | no | Poller | Current track, for other actions to read |

The `gs` prefix keeps clear of the `spotify*` globals the Mustached_Maniac suite
uses, in case it is still installed. The access token is held in memory only.

## Tuning

`MaxPollMs` in `src/SpotifyNowPlaying.cs` is the only dial. It caps how long the
poller sleeps, which sets how quickly a skip is noticed:

| Value | Requests/hour | Skip noticed within |
| --- | --- | --- |
| `10000` | ~360 | 10s |
| `5000` (default) | ~720 | 5s |
| `3000` | ~1200 | 3s |

Track *endings* are detected within about a second regardless: the poller reads
`duration_ms` and `progress_ms` and wakes at the boundary.

## Troubleshooting

Every log line from this integration starts with `[Spotify`. Filter the
Streamer.bot log (`logs/log_YYYYMMDD.log` in the Streamer.bot folder) on that.

| Log line | Meaning |
| --- | --- |
| No `[Spotify]` lines at all | The code never compiled or ran. Check the Name field and the Streamer.bot Started trigger. |
| `Init complete. Setup credentials present: False` | Code loaded; run `_SpotifySetup_`. |
| `Missing credentials. Run the Spotify Setup action first.` | Same as above. |
| `Seeded with '...' (not announced)` | Working. The first track after startup is deliberately not announced. |
| `Refresh failed (400) ... invalid_client` | Client ID/Secret do not match, or belong to a different Spotify app. |
| `Token exchange failed` during setup | Usually a redirect URI mismatch; check the trailing slash. |
| `Could not bind http://127.0.0.1:8975/callback/` | Something else holds port 8975. |
| `Could not write OBS file` | The folder for the OBS file is not writable; check the path in the `Poller started.` line. |

## License

[MIT](LICENSE)

---

## Support

☕ [Buy me a coffee on Ko-fi](http://ko-fi.com/ktulue)

Created by Ktulue | The Water Father 🌊
