# Spotify Now Playing for Streamer.bot — Design

**Date:** 2026-07-25
**Branch:** `feat/spotify-current-song`
**Status:** Approved

## Goal

Announce the current Spotify track in Twitch chat when it changes, and answer a
`!song` command on demand. Song and artist only. Nothing else.

Two prior implementations exist in this repo and both are being discarded rather
than patched. This document explains why, then specifies the replacement.

## Scope

**In scope**

- One-time OAuth setup driven by `%spotifyClientId%` and `%spotifyClientSecret%`
- A background poller that announces track changes in chat
- A `!song` command that reports what is playing now
- Chat output only

**Out of scope**

- OBS overlays, song requests, playback control, queue and playlist management,
  volume, blocked-song lists, recent-song history, requester attribution
- Podcasts and episodes — the user plays music exclusively
- Track duration and progress in the output. The poller reads `duration_ms` and
  `progress_ms` to schedule its next poll, but neither is displayed.

## Constraints

The Spotify account is Premium and will remain so. Since 11 February 2026 (9 March
for pre-existing apps), every Development Mode client ID requires Premium on the
owning account.

Extended quota mode now requires a registered business with 250,000 monthly active
users. This integration is permanently on the Development Mode tier, whose rate
limit Spotify does not publish beyond stating it is the lower of the two and is
measured over a rolling 30-second window.

Development Mode allows 5 authorized users per client ID and 1 client ID per
developer (raised to 25 as of July 2026). The owner is authorized automatically.

## Why the existing code is being replaced

### `SpotifyExample_v1` — setup action

Sound in outline; the browser-plus-`HttpListener` flow is still valid in 2026 and
is the basis for File 1. It carries weight we do not need: 12 OAuth scopes,
device enumeration, playback transfer, a user-profile fetch, and a chained call
into the auto-runner. Its response page loads three external images and a Google
Fonts stylesheet.

Two defects carried forward as fixes:

- `listener.GetContext()` (line 82) blocks indefinitely. Closing the browser
  without approving hangs the action until Streamer.bot restarts.
- No `state` parameter, so any page visited while the listener is open can post a
  code to it.

### `SpotifyAutoRunner_v1` — the polling engine

Polls `/v1/me/player` every second and writes 15+ globals. Defects:

1. **Line 83 uses `return` instead of `continue`.** If `spotify.exe` is not
   running, the loop exits permanently. This is the most severe bug in the file:
   closing Spotify for one second kills song display for the rest of the session.
2. **Token refresh runs after the request.** The GET fires on line 88; expiry is
   checked on lines 90–98. The request crossing the expiry boundary always fails.
3. **No 401 recovery.** Lines 155–167 log the status code and continue, so once
   the token lapses the loop logs errors indefinitely.
4. **204 No Content treated as success.** `IsSuccessStatusCode` is true for 204,
   so an idle Spotify drives `JObject.Parse("")` into an exception once per second.
5. **No null guard on `item`.** Line 104 throws whenever `item` is absent.
6. **Inconsistent artist handling.** Line 187 stores `artists[0]`; line 106 joins
   up to three. A collaboration displays differently depending on the path.
7. **Token expiry stored as `"MM/dd/yy - HH:mm"` local time** in a global.
   Minute granularity, DST-sensitive, and a parse failure is treated as expired.
8. **Access token persisted as a global**, so the auto-runner and the controls
   action each hold a copy that drifts out of sync.

### `SpotifyControls_v1`

1,217 lines implementing song requests, playlists, blocked songs, volume, queue,
and requester tracking. None of it is in scope. Its `!song` handler
(`SpotifyCurrentlyPlaying`, line 147) makes a second API call for data the
auto-runner already holds, and formats it without duration or progress.

Note for reference: it does handle 401 correctly (lines 641–654) — refresh and
retry once — which the auto-runner does not.

### `SpotifyExample_v2`

A reflection shim over `MustachedManiacUI.dll`. All 22 methods forward into a
closed-source binary. No logic to salvage, and the DLL dependency is the stated
reason for abandoning it.

## Architecture

Two C# files, three Streamer.bot actions.

### File 1 — `SpotifySetup.cs` (~90 lines)

```csharp
public class CPHInline
{
    private const string RedirectUri = "http://127.0.0.1:8975/callback/";
    private const string Scope       = "user-read-currently-playing";
    private const int    AuthTimeoutSeconds = 120;

    public bool Execute();
    private string AwaitAuthorizationCode(string clientId, string state);
    private bool   ExchangeCodeForTokens(string code, string id, string secret);
    private class TokenResponse { /* access_token, refresh_token, expires_in */ }
}
```

`Execute()` reads both arguments via `CPH.TryGetArg`, fails with a clear log
message if either is empty, persists them as globals, opens the browser, waits for
the callback, exchanges the code, and stores `spotifyRefreshToken`.

Changes from v1: a 120-second listener timeout, a `state` parameter generated and
verified round-trip, and a self-contained response page with no external requests.

**Redirect URI.** `http://127.0.0.1:8975/callback/`. Spotify requires only an
explicit loopback IP — never `localhost` — and permits HTTP because it is loopback.
Port and path are the developer's choice. Port 1400 from v1 is avoided because it
is Sonos's HTTP control port; 8975 sits outside the ephemeral range (49152–65535)
that Windows assigns dynamically, and outside the common dev ports. The constant
and the dashboard entry must match byte-for-byte including the trailing slash, or
the token exchange returns `INVALID_CLIENT: Invalid redirect URI`.

### File 2 — `SpotifyNowPlaying.cs` (~140 lines)

```csharp
public class CPHInline
{
    private const string Endpoint  = "https://api.spotify.com/v1/me/player/currently-playing";
    private const int    MinPollMs = 3000;
    private const int    MaxPollMs = 5000;

    private HttpClient _http;
    private string     _accessToken;
    private DateTime   _tokenExpiresUtc;
    private string     _lastTrackUri;
    private string     _lastErrorLogged;
    private volatile bool _running;

    public void Init();
    public void Dispose();
    public bool Execute();
    public bool CurrentSong();

    private NowPlaying FetchNowPlaying();
    private bool       EnsureValidToken();
    private bool       RefreshAccessToken();
    private void       LogOnce(string message);

    private class NowPlaying
    {
        public bool   HasTrack, IsPlaying;
        public string Uri, Name, Artists;
        public int    ProgressMs, DurationMs;
        public int    RemainingMs => Math.Max(0, DurationMs - ProgressMs);
        public string Display     => $"'{Name}' by {Artists}";
    }
}
```

`FetchNowPlaying()` is the single point where authentication, HTTP, status
handling, and JSON parsing live. Both entry points call it.

`Init()` constructs the `HttpClient`, loads credentials from globals, and sets
`_running = true`. `Dispose()` sets `_running = false`.

**The loop condition is `while (_running)`, not `while (true)`.** Streamer.bot
disposes the old instance and re-runs `Init()` on every recompile. Without the flag,
each edit leaves an orphaned poller running in parallel.

### Endpoint and scope

`GET /v1/me/player/currently-playing` returns the track, `progress_ms`,
`duration_ms`, and `is_playing` in one response, and requires only
**`user-read-currently-playing`**.

v1 used `/v1/me/player`, which needs the broader `user-read-playback-state`, in
order to read `device.volume_percent` — a field this design does not use.

The February 2026 field removals (`popularity`, `available_markets`,
`external_ids`, `followers`, and the entire Get User's Profile endpoint) do not
affect the player endpoints or any field used here.

### State — four persisted globals

| Global | Written by | Purpose |
|---|---|---|
| `spotifyClientId` | Setup | Token refresh |
| `spotifyClientSecret` | Setup | Token refresh |
| `spotifyRefreshToken` | Setup, refreshed on rotation | Obtain access tokens |
| `spotifyCurrentSong` | Poller | Convenience for other actions |

The access token is a class field, never a global. It is valid for one hour and
has exactly one owner, which avoids v1's drift between two copies.

`spotifyCurrentSong` is written for other Streamer.bot actions to read. `!song`
does not depend on it.

## Polling strategy

Clamped adaptive:

```csharp
sleepMs = Clamp(remainingMs + 1000, MinPollMs, MaxPollMs)
```

Mid-track, `remainingMs` is large and the sleep clamps to `MaxPollMs`. Near the
end it drops below the ceiling, so the poller wakes at the track boundary and the
announcement lands within roughly a second of the actual change.

| Strategy | Calls/hour | Track-change latency | Skip latency |
|---|---|---|---|
| v1 fixed 1s | 3,600 | up to 1s | up to 1s |
| Fixed 10s | 360 | up to 10s | up to 10s |
| Clamped adaptive, 5s ceiling | ~720 | ~1s | up to 5s |

The ceiling is the only tuning dial. Lower it for faster skip detection at
proportionally more requests; the track-boundary precision is unaffected either way.

The 3-second floor prevents a spin if a short track or an anomalous `progress_ms`
yields a near-zero remainder.

Spotify offers no webhooks or public WebSocket for playback state, so polling is
the only available mechanism.

## Error handling

**Every loop iteration is wrapped in `try`/`catch`, and every exit path is
`continue`. Nothing returns from the loop.** This is the direct fix for v1's line 83.

The `Process.GetProcesses()` check for `spotify.exe` is removed. If Spotify is not
running the API returns 204, which is already handled, so the check adds a
Windows-specific dependency and a bug without adding information.

### Token lifecycle

*Proactive.* Before every request, refresh if
`DateTime.UtcNow >= _tokenExpiresUtc - 60s`. A real `DateTime`, in UTC, in memory.

*Reactive.* If a request returns 401 regardless, refresh once and retry once. If
the retry also returns 401, log and continue — never loop.

*Rotation.* If a refresh response contains a new `refresh_token`, persist it.
Carried over from v1 lines 268–272 unchanged.

*Failure.* If refresh fails, log `Spotify refresh failed; re-run the Spotify Setup
action` and back off to `MaxPollMs`.

### Response handling

| Response | Meaning | Handling |
|---|---|---|
| 200 | Track playing | Parse, compare URI, announce on change |
| 204 | Nothing playing or Spotify closed | Clear cached song, sleep `MaxPollMs`, continue |
| 401 | Token expired | Refresh once, retry once |
| 429 | Rate limited | Honor `Retry-After`, sleep that long, continue |
| 5xx / network | Spotify or connectivity | `LogOnce`, sleep `MaxPollMs`, continue |

A null `item` is guarded even though the user is Premium and plays music only.

`LogOnce` suppresses repeats: a message identical to `_lastErrorLogged` is not
written again. A sustained outage produces one line rather than thousands.

### Behavioral decisions

- **No announcement on startup.** The first successful poll seeds `_lastTrackUri`
  without announcing, so restarting Streamer.bot does not post to chat.
- **Pause and resume do not announce.** The track URI is unchanged, so this falls
  out of change detection naturally. `!song` still reports a paused track.
- **All artists are joined** with `", "`. v1 capped at three in chat and one in
  the global; there is no cap in the API response and Twitch's 500-character limit
  is not a practical concern.

## Output

Poller, on track change — sent directly via `CPH.SendMessage`:

```
Now playing: 'Song Name' by Artist
Now playing: 'Song Name' by Artist One, Artist Two
```

`!song` — `CurrentSong()` sets the `currentSongDisplay` argument; a Send Message
sub-action posts `%currentSongDisplay%`. When nothing is playing it sets
`Nothing is playing right now.` instead.

**`CurrentSong()` always returns `true`.** A C# sub-action returning `false` halts
the entire action, which would suppress the very Send Message sub-action meant to
report the empty case. Branching is instead exposed through a second argument,
`spotifyHasTrack`, set to `true` or `false`, which a Streamer.bot logic sub-action
can test without affecting control flow.

The poller sends directly because a background loop has no sub-action chain to
delegate to. `!song` does, so the wording stays editable in the UI without
recompiling.

## Streamer.bot wiring

| Action | Trigger | Sub-actions |
|---|---|---|
| Spotify Setup | Manual, run once | Set argument `spotifyClientId` → Set argument `spotifyClientSecret` → Execute C# Code (File 1) |
| Spotify Now Playing | Streamer.bot started | Execute C# Code (File 2), **Name: `SpotifyNowPlaying`** |
| Song Command | Twitch command `!song` | Execute C# Method → `SpotifyNowPlaying` → `CurrentSong` → Send Message `%currentSongDisplay%` |

The **Name** field on Spotify Now Playing is required. Without it the method does
not appear in the Execute C# Method dropdown.

## Spotify dashboard setup

1. Create an app at `developer.spotify.com/dashboard` under the Premium account.
2. Redirect URI: `http://127.0.0.1:8975/callback/` — exactly, trailing slash included.
3. Select **Web API**.
4. Copy the Client ID and Client Secret into the two Set-argument sub-actions.

## Import/export packaging — deferred

Streamer.bot export strings are base64-encoded gzip-compressed JSON. Compression
and encoding are trivial to reproduce; the JSON schema is undocumented and
version-specific, so authoring one blind is unreliable.

A workable path exists: decode an existing export from this machine
(base64 → gunzip → JSON) to obtain the schema for this exact Streamer.bot version,
then generate a matching string.

This is deliberately sequenced after the code works. An export embeds the C# source
inside the blob, so shipping unproven code inside a generated import string means
debugging the code and the wiring simultaneously. Manual setup first; package the
verified result afterward.

## Testing

Automated testing is not practical — `CPHInline` compiles only inside Streamer.bot,
`CPH` has no public test harness, and the API requires live OAuth. Verification is
manual against the failure modes that broke v1.

**Setup**

1. Valid credentials complete the flow and store a refresh token.
2. Empty client ID or secret fails with a clear log message, no exception.
3. Closing the browser without approving times out after 120s and fails cleanly.
4. A mismatched dashboard redirect URI produces a legible error, not a hang.

**Poller**

5. Track change announces once, within ~1s of the actual change.
6. Skipping announces the new track within `MaxPollMs`.
7. Pause, then resume: no announcement, no error.
8. Closing Spotify entirely: 204 handled, no exception, **loop still alive** —
   reopening Spotify and playing resumes announcements without restarting the
   action. This is the v1 line-83 regression test.
9. Idle for over an hour: token refreshes proactively, announcements continue.
10. Revoking access in the Spotify account page: one clear log line pointing at
    the setup action, no error flood.
11. Editing and recompiling the code: exactly one poller runs afterward, not two.
12. A multi-artist track lists every artist.

**Command**

13. `!song` while playing sets `currentSongDisplay` and posts to chat.
14. `!song` with nothing playing posts `Nothing is playing right now.` — confirming
    the sub-action chain was not halted. This is the regression test for the
    return-value defect.
15. `!song` immediately after a track change reports the new track, not the old one.
16. `spotifyHasTrack` reads `true` while playing and `false` while idle.

## Open items

None. All design questions are resolved. Import/export packaging is deferred to a
follow-up phase by decision, not left undecided.
