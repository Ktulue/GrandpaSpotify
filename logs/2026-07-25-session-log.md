# Session Log — 25 July 2026

Working record of the design, build, and debugging session that produced the
Spotify now-playing integration.

This is a **structured record, not a verbatim transcript.** It captures decisions,
the reasoning behind them, findings that were expensive to establish, and the
state of play at the end of the session.

**Branch:** `feat/spotify-current-song`
**Repository:** `github.com/Ktulue/GrandpaSpotify` (private)

---

## 1. What we set out to do

Replace two over-built Spotify integrations with something minimal: announce the
current track in Twitch chat when it changes, and answer a `!song` command.
Song and artist only.

Starting material, now in `Examples/`:

| File | What it is |
| --- | --- |
| `SpotifyExample_v1` | One-time OAuth setup action |
| `SpotifyAutoRunner_v1` | The polling engine — 1s interval, 15+ globals |
| `SpotifyControls_v1` | 1,217 lines: requests, playlists, volume, queue, blocked songs |
| `SpotifyExample_v2` | Reflection shim over `MustachedManiacUI.dll` |
| `StreamerBotBaseExample` | Empty `CPHInline` skeleton |

All third-party work by Mustached_Maniac, kept for reference only.

## 2. Spotify API findings (as of July 2026)

These were researched rather than assumed, and they date quickly — worth
re-checking before relying on them again.

**OAuth migration, 27 November 2025.** Implicit grant flow removed. HTTP redirect
URIs removed *except* loopback. `localhost` as a redirect URI is dead — you must
write `127.0.0.1` or `[::1]` explicitly, with an explicit port. HTTP remains
permitted for loopback specifically.

**Development Mode lockdown, 11 February 2026** (9 March for pre-existing apps).
This is what actually killed v1:

- Premium required on the account owning the app
- 1 client ID per developer (raised to 25 in July 2026)
- 5 authorized users per client ID
- Reduced endpoint set

**Extended quota now requires a registered business with 250,000 monthly active
users.** There is no upgrade path for a personal integration — this project is on
the Development Mode tier permanently.

**Field removals, February 2026.** `popularity`, `available_markets`,
`external_ids`, `followers` stripped from various objects; the Get User's Profile
endpoint removed entirely. **Player endpoints were not affected** — `item.name`,
`item.artists`, `item.duration_ms`, `progress_ms`, `is_playing`, and album images
all survive.

**Rate limits are not published.** Measured over a rolling 30-second window.
Development Mode is stated to be the lower tier with no number given. 429
responses carry `Retry-After`.

**Authorization Code flow with a client secret is still supported** and carries no
deprecation notice. PKCE is recommended only where a secret can't be stored
safely, which doesn't apply here.

**No push mechanism exists.** Spotify offers no webhooks or public WebSocket for
playback state, so polling is the only option.

## 3. Design decisions and why

**Chat only, no OBS overlay.** Decided after establishing that an on-demand
`!song` cannot be stale — a live query beats any cache — so the poller's only
real justification was automatic announcements, which was wanted.

**Clamped adaptive polling** rather than a fixed interval:

```
sleepMs = Clamp(remainingMs + 1000, 3000, 5000)
```

Mid-track this pins to the 5s ceiling; near the end it shrinks to the true
remainder so the poller wakes *at* the track boundary. The result is ~1s
announcement latency at the same request volume as fixed-5s polling. `MaxPollMs`
is the only tuning dial and sets skip-detection latency.

| Strategy | Requests/hour | Track change | Skip |
| --- | --- | --- | --- |
| v1 fixed 1s | 3,600 | up to 1s | up to 1s |
| Fixed 10s | 360 | up to 10s | up to 10s |
| Clamped adaptive, 5s ceiling | ~720 | ~1s | up to 5s |

**One scope.** `user-read-currently-playing` against
`/v1/me/player/currently-playing`, which returns the track, `progress_ms`,
`duration_ms`, and `is_playing` in a single response. v1 used `/v1/me/player`
(needing `user-read-playback-state`) purely to read `device.volume_percent`.
v1 requested twelve scopes.

**Redirect URI moved off port 1400.** That was Mustached_Maniac's arbitrary
choice and it collides with Sonos's HTTP control port. Settled on
`http://127.0.0.1:8975/callback/` — outside the ephemeral range (49152–65535)
that Windows hands out, and clear of common dev ports.

**All artists joined, never truncated.** v1 was inconsistent: three in chat
(`SpotifyAutoRunner_v1:106`), one in the global (line 187).

**`!song` queries live rather than reading the cached global.** Reversed from an
earlier decision during design review: a dead poller would otherwise make `!song`
confidently report a track that ended twenty minutes ago. Silently wrong is worse
than loudly broken.

**Timer-free, `Execute()`-driven loop with `Dispose()` teardown**, chosen over a
background thread started in `Init()`, on debuggability grounds. Section 6 below
shows this was the right call.

## 4. The eight defects in `SpotifyAutoRunner_v1`

Documented because they justify a rewrite over a patch, and because the new code
must not reproduce them.

| # | Defect | Location |
| --- | --- | --- |
| 1 | `return` instead of `continue` — loop dies permanently when Spotify closes | line 83 |
| 2 | Token refresh checked *after* the request it protects | lines 88 vs 90–98 |
| 3 | 401 logged but never triggers a refresh | lines 155–167 |
| 4 | 204 No Content treated as success → `JObject.Parse("")` throws once per second | line 100 |
| 5 | No null guard on `item` | line 104 |
| 6 | Artists joined inconsistently | lines 106 vs 187 |
| 7 | Expiry stored as a local-time string at minute granularity | line 91 |
| 8 | Access token persisted as a global; two actions held drifting copies | line 274 |

Defect 1 is the severe one. `SpotifyControls_v1` handles 401 correctly
(lines 641–654) — the auto-runner simply doesn't.

## 5. Defects introduced during this session

Recorded honestly, since both were mine.

**Global namespace collision.** The spec specified `spotifyClientId`,
`spotifyClientSecret`, and `spotifyRefreshToken` — the *identical* names the
Mustached_Maniac suite uses. Those names were lifted from v1's code without
considering that v1 would still be installed, which it was, with
`Spotify Initialization` and `Spotify Auto Runner` both enabled and writing the
same globals. Renamed to `gsClientId`, `gsClientSecret`, `gsRefreshToken`,
`gsCurrentSong`. Action arguments stayed `spotifyClientId` /
`spotifyClientSecret` as originally requested — they're action-scoped and can't
collide. Fixed in `9046880`.

**Credential caching in `Init()`.** Client ID and secret were read once at
startup, but those globals only exist after a successful setup run. A poller
starting before setup had ever completed cached two nulls and failed forever,
even once setup later wrote them — a restart was required. Now read fresh inside
`RefreshAccessToken()`. Fixed in `9046880`.

This second one is the *same class of bug* the project criticises v1 for at
line 274: cached state drifting from its source.

**A wrong call during debugging.** Reported today's Streamer.bot log as 0 bytes
based on a directory listing. It was 1.7 MB — Windows hadn't flushed the size to
the directory entry while the file handle was open. Corrected on the next read.

**Return-value defect, caught before shipping.** The spec originally had
`CurrentSong()` return `false` when nothing was playing so the action could
branch. Streamer.bot treats `false` as "halt the entire action", which would have
suppressed the very Send Message meant to report the empty case. Caught during
spec self-review; branching moved to a `spotifyHasTrack` argument.

## 6. Debugging: why nothing reached chat

Symptom: both actions installed and compiled, Spotify playing, nothing in chat.

**Evidence gathered** from
`C:\Users\...\AppData\Local\Streamer.bot-x64-1.0.4\logs\log_20260725.log`:

- **Zero `[Spotify]` lines**, ever. The new code had never executed.
- `InlineCode :: Creating and compiling instance for ''` repeatedly — compiles
  only, and with an empty **Name** field.
- `Failed to refresh token: {"error":"invalid_client"}` + `SPOTIFY AUTO RUNNER
  ERROR: Unauthorized`, firing once per second continuously.

**Three distinct root causes:**

1. **Compiling is not executing.** Streamer.bot's Compile button constructs an
   instance and calls `Init()`; it never calls `Execute()`. Every "run" so far had
   been a compile. This alone explains the silence.

2. **A zombie poller.** The old auto-runner was deleted from `actions.json` —
   verified, only `_SpotifySetup_` and `_SpotifyNowPlaying_` remain out of 560
   actions — yet it kept logging once per second. Its `while (true)` loop had no
   exit condition, and **deleting an action does not stop a thread already
   running.** It survives until the process restarts. This is precisely the
   failure the `while (_running)` + `Dispose()` design prevents.

3. **The `invalid_client` errors were v1's, not ours.** Every one came from the
   old runner's log strings. The new code prefixes everything with `[Spotify]`.
   Attribution mattered — those errors were being read as evidence about the new
   integration when they said nothing about it.

**Observability gap found and closed.** `Init()` and `Dispose()` were silent, so
there was no way to confirm from the log that the class had even loaded. Both now
log, and `Init()` reports whether setup credentials are present. Since `Init()`
runs on every compile, this gives a checkpoint that needs no OAuth and no
trigger — commit `15a67c4`.

## 7. State at end of session

**Committed and pushed:**

| Commit | Contents |
| --- | --- |
| `c0a2ad4` | Repository initialised — README, .gitignore, `Examples/` |
| `307c576` | Design spec |
| `fb1efdd` | Implementation plan |
| `ed97de1` | `src/SpotifySetup.cs` |
| `35370f6` | `src/SpotifyNowPlaying.cs` |
| `9046880` | Global namespacing + credential caching fix |
| `15a67c4` | Init/Dispose lifecycle logging |

**Not yet done:**

- The integration has **never successfully run**. No verification case has passed.
- Task 7 of the plan — README setup docs, spec correction, pull request — is
  deliberately held until verification passes.
- No PR is open.

**Immediate next steps:**

1. Restart Streamer.bot — kills the zombie v1 loop permanently, since the config
   no longer contains it
2. Re-paste both files from `src/` — the copies in Streamer.bot predate the last
   two commits
3. Set the code block **Name** to `SpotifyNowPlaying` (required for the
   Execute C# Method dropdown, currently `''`)
4. Compile — expect `[Spotify] Init complete. Setup credentials present: False`.
   **This is the checkpoint that has never yet been reached.**
5. Right-click `_SpotifySetup_` → **Test** (the parent action, so the two Set
   Argument sub-actions run first)
6. Compile again — expect `Setup credentials present: True`
7. Test `_SpotifyNowPlaying_` — expect `Poller started.` then `Seeded with ...`

**Open question:** whether `invalid_client` recurs once the new code actually
runs. If it does, it means the Client ID/Secret in the Set Argument sub-actions
don't belong to the same Spotify app that has `http://127.0.0.1:8975/callback/`
registered. The full response body is logged, and `error_description` will
distinguish bad credentials from a redirect URI mismatch.

## 8. Deferred by decision

**Streamer.bot import/export packaging.** Export strings are base64-encoded
gzipped JSON; the schema is undocumented and version-specific. A workable route
exists — decode an existing export from this machine to learn the schema, then
generate a matching string. Deliberately sequenced *after* the code is verified
working, because an export embeds the C# source, and shipping unproven code
inside a generated import string means debugging the code and the wiring at once.

**Automated testing.** Not practical. Streamer.bot injects `CPH` and `args` into
the class at compile time, so neither file compiles standalone without a codegen
step splicing in a stub base class — scaffolding not worth building for ~530
lines. The one behavior manual observation can't confirm is the clamped sleep
calculation, so the poller logs its computed interval each cycle via `LogDebug`
and it's verified by reading the log.
