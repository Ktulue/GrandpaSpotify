# Spotify Now Playing Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Announce the current Spotify track in Twitch chat when it changes, and answer a `!song` command on demand — song and artist only.

**Architecture:** Two standalone C# files pasted into Streamer.bot code actions. `SpotifySetup.cs` runs once to complete an OAuth authorization-code exchange and store a refresh token. `SpotifyNowPlaying.cs` holds a background poller (`Execute`) and the `!song` handler (`CurrentSong`), both calling one shared `FetchNowPlaying()`. State lives in four persisted Streamer.bot globals; the access token stays in memory.

**Tech Stack:** C# targeting .NET Framework 4.8 (Streamer.bot's runtime), `HttpClient`, `HttpListener`, `Newtonsoft.Json` (bundled with Streamer.bot), Spotify Web API.

---

## Before You Start

**Read the design spec first:** `docs/superpowers/specs/2026-07-25-spotify-now-playing-design.md`. It explains why both prior implementations are being replaced rather than patched, and lists the eight specific defects this code must not reproduce.

**Critical context about verification.** There is no automated test suite and none can be added cheaply. Streamer.bot injects the `CPH` helper object and the `args` dictionary into your class at compile time — neither is declared in the source file. A standalone compile therefore fails on every `CPH.` reference unless you first generate a modified copy that inherits a stub base class. That scaffolding is not worth building for 230 lines.

**Consequence:** every task that produces code ends with a manual verification step run inside Streamer.bot. Do not skip them and do not mark a task complete because the file was written. The file compiling inside Streamer.bot's editor is the first real signal you get.

**Streamer.bot API reference:** https://docs.streamer.bot/api/csharp

**Working branch:** `feat/spotify-current-song` — already created and pushed. Do not commit to `main`.

---

## File Structure

| File | Responsibility |
| --- | --- |
| `src/SpotifySetup.cs` | One-time OAuth. Browser consent, loopback callback capture, code-to-token exchange, refresh token storage. Run manually, once. |
| `src/SpotifyNowPlaying.cs` | Everything at runtime. Token refresh, the currently-playing fetch, the polling loop, the `!song` handler. |
| `README.md` | Modify: replace the placeholder Setup section with real instructions. |

The two files never reference each other. They communicate only through Streamer.bot globals, which is what allows setup to carry `HttpListener` code the poller never loads.

`src/` is a plain folder holding text that gets pasted into Streamer.bot. It is not a compilable project and must not gain a `.csproj`.

---

## Task 1: Setup action — OAuth authorization

**Files:**
- Create: `src/SpotifySetup.cs`

- [ ] **Step 1: Create the directory**

```bash
mkdir -p src
```

- [ ] **Step 2: Write `src/SpotifySetup.cs`**

```csharp
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;

public class CPHInline
{
    private const string RedirectUri = "http://127.0.0.1:8975/callback/";
    private const string Scope = "user-read-currently-playing";
    private const int AuthTimeoutSeconds = 120;

    private readonly HttpClient _http = new HttpClient();

    public bool Execute()
    {
        string clientId;
        string clientSecret;

        if (!CPH.TryGetArg("spotifyClientId", out clientId) || string.IsNullOrWhiteSpace(clientId))
        {
            CPH.LogError("[Spotify Setup] Argument 'spotifyClientId' is missing or empty.");
            return false;
        }

        if (!CPH.TryGetArg("spotifyClientSecret", out clientSecret) || string.IsNullOrWhiteSpace(clientSecret))
        {
            CPH.LogError("[Spotify Setup] Argument 'spotifyClientSecret' is missing or empty.");
            return false;
        }

        clientId = clientId.Trim();
        clientSecret = clientSecret.Trim();

        try
        {
            string state = Guid.NewGuid().ToString("N");

            string code = AwaitAuthorizationCode(clientId, state);
            if (code == null)
            {
                return false;
            }

            if (!ExchangeCodeForTokens(code, clientId, clientSecret))
            {
                return false;
            }

            CPH.SetGlobalVar("spotifyClientId", clientId, true);
            CPH.SetGlobalVar("spotifyClientSecret", clientSecret, true);
            CPH.LogInfo("[Spotify Setup] Authorization complete. Refresh token stored.");
            return true;
        }
        catch (Exception ex)
        {
            CPH.LogError("[Spotify Setup] Unexpected failure: " + ex.Message);
            return false;
        }
    }

    private string AwaitAuthorizationCode(string clientId, string state)
    {
        string authUrl = "https://accounts.spotify.com/authorize"
            + "?client_id=" + Uri.EscapeDataString(clientId)
            + "&response_type=code"
            + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
            + "&scope=" + Uri.EscapeDataString(Scope)
            + "&state=" + Uri.EscapeDataString(state);

        HttpListener listener = new HttpListener();
        listener.Prefixes.Add(RedirectUri);

        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            CPH.LogError("[Spotify Setup] Could not bind " + RedirectUri
                + " - the port may already be in use. " + ex.Message);
            return null;
        }

        try
        {
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

            IAsyncResult pending = listener.BeginGetContext(null, null);
            if (!pending.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(AuthTimeoutSeconds)))
            {
                CPH.LogError("[Spotify Setup] Timed out after " + AuthTimeoutSeconds
                    + "s waiting for authorization. Run the action again.");
                return null;
            }

            HttpListenerContext context = listener.EndGetContext(pending);
            string code = context.Request.QueryString["code"];
            string returnedState = context.Request.QueryString["state"];
            string error = context.Request.QueryString["error"];
            string message;

            if (!string.IsNullOrEmpty(error))
            {
                CPH.LogError("[Spotify Setup] Spotify returned an error: " + error);
                message = "Authorization was denied.";
                code = null;
            }
            else if (returnedState != state)
            {
                CPH.LogError("[Spotify Setup] State mismatch. Rejecting this callback.");
                message = "State mismatch. Authorization rejected.";
                code = null;
            }
            else if (string.IsNullOrEmpty(code))
            {
                CPH.LogError("[Spotify Setup] Callback contained no authorization code.");
                message = "No authorization code received.";
                code = null;
            }
            else
            {
                message = "Spotify authorization complete. You can close this tab.";
            }

            WriteResponse(context.Response, message);
            return code;
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    private void WriteResponse(HttpListenerResponse response, string message)
    {
        string html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\">"
            + "<title>Spotify Authorization</title></head>"
            + "<body style=\"font-family:sans-serif;text-align:center;padding:3rem\"><h2>"
            + WebUtility.HtmlEncode(message)
            + "</h2></body></html>";

        byte[] buffer = Encoding.UTF8.GetBytes(html);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        response.OutputStream.Write(buffer, 0, buffer.Length);
        response.OutputStream.Close();
    }

    private bool ExchangeCodeForTokens(string code, string clientId, string clientSecret)
    {
        FormUrlEncodedContent form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("redirect_uri", RedirectUri)
        });

        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post,
            "https://accounts.spotify.com/api/token");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId + ":" + clientSecret)));
        request.Content = form;

        HttpResponseMessage response = _http.SendAsync(request).Result;
        string content = response.Content.ReadAsStringAsync().Result;

        if (!response.IsSuccessStatusCode)
        {
            CPH.LogError("[Spotify Setup] Token exchange failed ("
                + (int)response.StatusCode + "): " + content);
            return false;
        }

        TokenResponse token = JsonConvert.DeserializeObject<TokenResponse>(content);
        if (token == null || string.IsNullOrEmpty(token.refresh_token))
        {
            CPH.LogError("[Spotify Setup] Token response contained no refresh_token: " + content);
            return false;
        }

        CPH.SetGlobalVar("spotifyRefreshToken", token.refresh_token, true);
        return true;
    }

    private class TokenResponse
    {
        public string access_token { get; set; }
        public string refresh_token { get; set; }
        public string token_type { get; set; }
        public string scope { get; set; }
        public int expires_in { get; set; }
    }
}
```

- [ ] **Step 3: Confirm the four deliberate differences from v1**

Read your file and check each against `Examples/SpotifyExample_v1`:

1. **Timeout.** `BeginGetContext` + `WaitOne(120s)`, not v1's bare `listener.GetContext()` (line 82) which blocks forever.
2. **State parameter.** Generated, sent, and compared on return. v1 had none.
3. **Basic auth header** on the token exchange, per Spotify's documentation. v1 put `client_id` and `client_secret` in the form body (line 124).
4. **One scope.** `user-read-currently-playing`. v1 requested twelve (line 71).

Also confirm the response HTML makes **zero external requests** — v1's loaded two remote images and a Google Fonts stylesheet.

- [ ] **Step 4: Commit**

```bash
git add src/SpotifySetup.cs
git commit -m "feat: add Spotify OAuth setup action"
```

---

## Task 2: Runtime action — poller and command handler

**Files:**
- Create: `src/SpotifyNowPlaying.cs`

- [ ] **Step 1: Write `src/SpotifyNowPlaying.cs`**

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json.Linq;

public class CPHInline
{
    private const string Endpoint = "https://api.spotify.com/v1/me/player/currently-playing";
    private const string TokenUrl = "https://accounts.spotify.com/api/token";
    private const int MinPollMs = 3000;
    private const int MaxPollMs = 5000;

    private HttpClient _http;
    private string _clientId;
    private string _clientSecret;
    private string _accessToken;
    private DateTime _tokenExpiresUtc;
    private string _lastTrackUri;
    private string _lastErrorLogged;
    private volatile bool _running;

    public void Init()
    {
        _http = new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);

        _clientId = CPH.GetGlobalVar<string>("spotifyClientId", true);
        _clientSecret = CPH.GetGlobalVar<string>("spotifyClientSecret", true);

        _accessToken = null;
        _tokenExpiresUtc = DateTime.MinValue;
        _lastTrackUri = null;
        _lastErrorLogged = null;
        _running = true;
    }

    public void Dispose()
    {
        _running = false;
    }

    public bool Execute()
    {
        CPH.LogInfo("[Spotify] Poller started.");
        bool firstPoll = true;

        while (_running)
        {
            int sleepMs = MaxPollMs;

            try
            {
                NowPlaying now = FetchNowPlaying();

                if (now != null && now.HasTrack)
                {
                    CPH.SetGlobalVar("spotifyCurrentSong", now.Display, false);

                    if (now.Uri != _lastTrackUri)
                    {
                        if (firstPoll)
                        {
                            CPH.LogInfo("[Spotify] Seeded with " + now.Display + " (not announced).");
                        }
                        else
                        {
                            CPH.SendMessage("Now playing: " + now.Display);
                        }

                        _lastTrackUri = now.Uri;
                    }

                    sleepMs = Clamp(now.RemainingMs + 1000, MinPollMs, MaxPollMs);
                    firstPoll = false;
                }
                else if (now != null)
                {
                    CPH.SetGlobalVar("spotifyCurrentSong", "", false);
                    _lastTrackUri = null;
                    firstPoll = false;
                }
            }
            catch (Exception ex)
            {
                LogOnce("[Spotify] Poll error: " + ex.Message);
            }

            CPH.LogDebug("[Spotify] Next poll in " + sleepMs + "ms.");
            CPH.Wait(sleepMs);
        }

        CPH.LogInfo("[Spotify] Poller stopped.");
        return true;
    }

    public bool CurrentSong()
    {
        try
        {
            NowPlaying now = FetchNowPlaying();

            if (now != null && now.HasTrack)
            {
                CPH.SetArgument("currentSongDisplay", now.Display);
                CPH.SetArgument("spotifyHasTrack", true);
            }
            else
            {
                CPH.SetArgument("currentSongDisplay", "Nothing is playing right now.");
                CPH.SetArgument("spotifyHasTrack", false);
            }
        }
        catch (Exception ex)
        {
            CPH.LogError("[Spotify] !song failed: " + ex.Message);
            CPH.SetArgument("currentSongDisplay", "Nothing is playing right now.");
            CPH.SetArgument("spotifyHasTrack", false);
        }

        // Always true. Returning false halts every remaining sub-action,
        // which would suppress the Send Message that reports the empty case.
        return true;
    }

    private NowPlaying FetchNowPlaying()
    {
        if (!EnsureValidToken())
        {
            return null;
        }

        HttpResponseMessage response = Get(Endpoint);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (!RefreshAccessToken())
            {
                return null;
            }

            response = Get(Endpoint);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                LogOnce("[Spotify] Still unauthorized after refresh. Re-run the Spotify Setup action.");
                return null;
            }
        }

        if ((int)response.StatusCode == 429)
        {
            int retryAfter = 5;
            if (response.Headers.RetryAfter != null && response.Headers.RetryAfter.Delta.HasValue)
            {
                retryAfter = (int)response.Headers.RetryAfter.Delta.Value.TotalSeconds;
            }

            LogOnce("[Spotify] Rate limited. Waiting " + retryAfter + "s.");
            CPH.Wait(Math.Max(1, retryAfter) * 1000);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return new NowPlaying();
        }

        if (!response.IsSuccessStatusCode)
        {
            LogOnce("[Spotify] HTTP " + (int)response.StatusCode + " from currently-playing.");
            return null;
        }

        string body = response.Content.ReadAsStringAsync().Result;
        if (string.IsNullOrWhiteSpace(body))
        {
            return new NowPlaying();
        }

        JObject json = JObject.Parse(body);
        JToken item = json["item"];

        if (item == null || item.Type == JTokenType.Null)
        {
            return new NowPlaying();
        }

        NowPlaying result = new NowPlaying();
        result.HasTrack = true;
        result.Uri = (string)item["uri"];
        result.Name = (string)item["name"];
        result.IsPlaying = json["is_playing"] != null && (bool)json["is_playing"];
        result.DurationMs = item["duration_ms"] != null ? (int)item["duration_ms"] : 0;
        result.ProgressMs = json["progress_ms"] != null
            && json["progress_ms"].Type != JTokenType.Null
            ? (int)json["progress_ms"]
            : 0;

        JToken artists = item["artists"];
        if (artists != null)
        {
            result.Artists = string.Join(", ", artists
                .Select(a => (string)a["name"])
                .Where(n => !string.IsNullOrEmpty(n)));
        }

        if (string.IsNullOrEmpty(result.Artists))
        {
            result.Artists = "Unknown Artist";
        }

        _lastErrorLogged = null;
        return result;
    }

    private HttpResponseMessage Get(string url)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        return _http.SendAsync(request).Result;
    }

    private bool EnsureValidToken()
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpiresUtc.AddSeconds(-60))
        {
            return true;
        }

        return RefreshAccessToken();
    }

    private bool RefreshAccessToken()
    {
        string refreshToken = CPH.GetGlobalVar<string>("spotifyRefreshToken", true);

        if (string.IsNullOrEmpty(refreshToken)
            || string.IsNullOrEmpty(_clientId)
            || string.IsNullOrEmpty(_clientSecret))
        {
            LogOnce("[Spotify] Missing credentials. Run the Spotify Setup action first.");
            return false;
        }

        FormUrlEncodedContent form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new KeyValuePair<string, string>("refresh_token", refreshToken)
        });

        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(_clientId + ":" + _clientSecret)));
        request.Content = form;

        HttpResponseMessage response = _http.SendAsync(request).Result;
        string content = response.Content.ReadAsStringAsync().Result;

        if (!response.IsSuccessStatusCode)
        {
            LogOnce("[Spotify] Refresh failed (" + (int)response.StatusCode
                + "). Re-run the Spotify Setup action. " + content);
            return false;
        }

        JObject json = JObject.Parse(content);
        _accessToken = (string)json["access_token"];

        int expiresIn = json["expires_in"] != null ? (int)json["expires_in"] : 3600;
        _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn);

        string rotated = (string)json["refresh_token"];
        if (!string.IsNullOrEmpty(rotated))
        {
            CPH.SetGlobalVar("spotifyRefreshToken", rotated, true);
            CPH.LogInfo("[Spotify] Refresh token rotated and stored.");
        }

        _lastErrorLogged = null;
        return !string.IsNullOrEmpty(_accessToken);
    }

    private void LogOnce(string message)
    {
        if (message == _lastErrorLogged)
        {
            return;
        }

        _lastErrorLogged = message;
        CPH.LogWarn(message);
    }

    private static int Clamp(int value, int min, int max)
    {
        if (value < min)
        {
            return min;
        }

        if (value > max)
        {
            return max;
        }

        return value;
    }

    private class NowPlaying
    {
        public bool HasTrack;
        public bool IsPlaying;
        public string Uri;
        public string Name;
        public string Artists;
        public int ProgressMs;
        public int DurationMs;

        public int RemainingMs
        {
            get { return Math.Max(0, DurationMs - ProgressMs); }
        }

        public string Display
        {
            get { return "'" + Name + "' by " + Artists; }
        }
    }
}
```

- [ ] **Step 2: Verify each v1 defect is absent**

Walk the file and confirm all eight. Each maps to a specific line in `Examples/SpotifyAutoRunner_v1`:

| v1 defect | v1 location | What to confirm here |
| --- | --- | --- |
| `return` kills the loop | line 83 | No `return` inside `while (_running)`. The `catch` falls through to `CPH.Wait`. |
| Refresh after the request | lines 88 vs 90–98 | `EnsureValidToken()` is the first statement in `FetchNowPlaying()`. |
| No 401 recovery | lines 155–167 | 401 branch refreshes once and retries once, then gives up. |
| 204 crashes the parse | line 100 | `HttpStatusCode.NoContent` returns an empty `NowPlaying` before any parsing. |
| No null guard on `item` | line 104 | `item == null \|\| item.Type == JTokenType.Null` returns early. |
| Artists inconsistent | lines 106 vs 187 | Exactly one join, no `.Take(3)`, used everywhere via `Display`. |
| Expiry as a local-time string | line 91 | `_tokenExpiresUtc` is a `DateTime` in UTC, in memory. |
| Access token in a global | line 274 | `_accessToken` is a private field. Never passed to `SetGlobalVar`. |

- [ ] **Step 3: Confirm `CurrentSong()` returns `true` on every path**

There are three `return true` exits and no `return false`. A `false` here halts the action and would suppress the Send Message sub-action that reports "Nothing is playing right now." Branching is exposed through the `spotifyHasTrack` argument instead.

- [ ] **Step 4: Commit**

```bash
git add src/SpotifyNowPlaying.cs
git commit -m "feat: add Spotify now-playing poller and !song handler"
```

---

## Task 3: Spotify dashboard and Streamer.bot wiring

No code. This configures the environment the code runs in.

**Files:** none.

- [ ] **Step 1: Confirm the Spotify app**

At https://developer.spotify.com/dashboard, on your Premium account:

- Redirect URI is exactly `http://127.0.0.1:8975/callback/`, trailing slash included
- **Web API** is selected
- Client ID and Client Secret are copied somewhere you can paste from

A redirect URI mismatch fails at the token exchange with `INVALID_CLIENT: Invalid redirect URI`, which reads like a credentials problem and sends you looking in the wrong place.

- [ ] **Step 2: Create the "Spotify Setup" action**

Three sub-actions in order:

1. **Core → Logic → Set Argument** — name `spotifyClientId`, value = your Client ID
2. **Core → Logic → Set Argument** — name `spotifyClientSecret`, value = your Client Secret
3. **Core → C# → Execute C# Code** — paste all of `src/SpotifySetup.cs`

No trigger. You run this one by hand.

- [ ] **Step 3: Create the "Spotify Now Playing" action**

One sub-action: **Core → C# → Execute C# Code**, pasting all of `src/SpotifyNowPlaying.cs`.

In that sub-action's settings, **set the Name field to `SpotifyNowPlaying`.**

This is load-bearing. Without a Name, the code block does not appear in the Execute C# Method dropdown and Task 5 cannot be wired.

Trigger: **Core → Streamer.bot → Started**.

- [ ] **Step 4: Create the "Song Command" action**

Two sub-actions in order:

1. **Core → C# → Execute C# Method** — select code block `SpotifyNowPlaying`, method `CurrentSong`
2. **Twitch → Send Message** — message `%currentSongDisplay%`

Trigger: a Twitch command, `!song`.

- [ ] **Step 5: Confirm both files compile**

Streamer.bot compiles on save and reports errors in the sub-action editor. Both must compile clean before continuing. This is the first genuine signal that the code is valid — there is no earlier one.

---

## Task 4: Verify setup (spec tests 1–4)

**Files:** none. Manual verification in Streamer.bot.

- [ ] **Step 1: Test 2 first — empty credentials**

Blank the value on the `spotifyClientId` Set Argument sub-action and run "Spotify Setup".

Expected: log reads `[Spotify Setup] Argument 'spotifyClientId' is missing or empty.` No exception, no browser. Restore the value afterward.

Run the failure case before the success case — once a refresh token is stored, re-testing failures means revoking access to get back to a clean state.

- [ ] **Step 2: Test 3 — authorization timeout**

Run "Spotify Setup". When the browser opens, close the tab without approving. Wait two minutes.

Expected: `[Spotify Setup] Timed out after 120s waiting for authorization. Run the action again.` Streamer.bot stays responsive throughout — the action does not hang. This is the v1 line-82 regression test.

- [ ] **Step 3: Test 1 — successful authorization**

Run "Spotify Setup" and approve in the browser.

Expected:
- Browser shows "Spotify authorization complete. You can close this tab."
- Log reads `[Spotify Setup] Authorization complete. Refresh token stored.`
- Globals tab shows `spotifyClientId`, `spotifyClientSecret`, and `spotifyRefreshToken`, all persisted

- [ ] **Step 4: Test 4 — redirect URI mismatch**

In the Spotify dashboard, temporarily change the redirect URI (drop the trailing slash). Run "Spotify Setup" again.

Expected: a legible `[Spotify Setup] Token exchange failed (400): ...INVALID_CLIENT...` in the log. Not a hang, not a silent failure.

**Restore the dashboard URI to `http://127.0.0.1:8975/callback/` and re-run setup to confirm it succeeds again.**

---

## Task 5: Verify the poller (spec tests 5–12)

**Files:** none. Manual verification.

Enable Streamer.bot's debug logging first — Test 4 below reads `LogDebug` output.

- [ ] **Step 1: Test 5 — announce on track change**

Restart Streamer.bot with Spotify playing. Let a track end naturally.

Expected: log shows `[Spotify] Seeded with ... (not announced)` on the first poll, **no chat message on startup**, then `Now playing: 'Track' by Artist` within about a second of the actual change.

- [ ] **Step 2: Test 6 — announce on skip**

Skip a track in Spotify.

Expected: the new track is announced within 5 seconds (`MaxPollMs`).

- [ ] **Step 3: Test 7 — pause and resume are silent**

Pause Spotify, wait 15 seconds, resume.

Expected: no chat message either way, no errors. The track URI is unchanged, so change detection never fires.

- [ ] **Step 4: Verify the clamped sleep math**

Read the log while a track plays through to its end.

Expected: `[Spotify] Next poll in 5000ms.` for most of the track, then values **below** 5000 as the track approaches its end, then back to 5000. Nothing below 3000 (`MinPollMs`).

This is the only check that confirms adaptive polling is working rather than degrading to a fixed interval, and it is why the `LogDebug` line exists.

- [ ] **Step 5: Test 8 — the loop survives Spotify closing**

**This is the most important test in the plan.** It is the direct regression test for v1's line 83, the defect that made the original unusable.

Close Spotify entirely. Wait 30 seconds. Reopen Spotify and play something.

Expected:
- No exception flood while Spotify is closed
- Log shows `[Spotify] Next poll in 5000ms.` continuing throughout — **the loop is still alive**
- `spotifyCurrentSong` clears to empty
- When playback resumes, the next track announces normally with **no need to restart the action**

If announcements do not resume on their own, the loop died. Stop and fix before continuing.

- [ ] **Step 6: Test 9 — proactive token refresh**

Leave the poller running for over an hour with music playing.

Expected: announcements continue past the 60-minute mark. No `401` in the log — `EnsureValidToken()` should refresh before the token lapses, so the reactive 401 path never fires.

- [ ] **Step 7: Test 10 — revoked access**

At https://www.spotify.com/account/apps/, remove the app. Wait for the next refresh.

Expected: **one** log line — `[Spotify] Refresh failed (400). Re-run the Spotify Setup action.` — not a repeating flood. `LogOnce` suppresses the duplicates.

Re-run "Spotify Setup" to restore access.

- [ ] **Step 8: Test 11 — no duplicate pollers after a recompile**

With the poller running, open the C# sub-action, make a trivial edit (add a blank line), and save to force a recompile.

Expected: log shows `[Spotify] Poller stopped.` followed by `[Spotify] Poller started.` Exactly one `Next poll in ...` line per interval afterward — not two interleaved.

Two pollers running in parallel means `Dispose()` is not being called or `_running` is not being honored.

- [ ] **Step 9: Test 12 — multiple artists**

Play a track with two or more credited artists.

Expected: every artist listed, comma-separated. Not truncated at three, not just the first.

---

## Task 6: Verify the command (spec tests 13–16)

**Files:** none. Manual verification.

- [ ] **Step 1: Test 13 — `!song` while playing**

Type `!song` in your Twitch chat with music playing.

Expected: the bot replies `'Track' by Artist`. Note the reply has no `Now playing:` prefix — that prefix belongs to the poller's announcement. Change the Send Message sub-action if you want them to match.

- [ ] **Step 2: Test 14 — `!song` with nothing playing**

Pause or close Spotify, then type `!song`.

Expected: the bot replies `Nothing is playing right now.`

**This is the regression test for the return-value defect.** If nothing is posted at all, `CurrentSong()` returned `false` somewhere and halted the sub-action chain before the Send Message ran.

- [ ] **Step 3: Test 15 — `!song` right after a track change**

Skip a track, then immediately type `!song`.

Expected: the **new** track. `CurrentSong()` queries Spotify live rather than reading the cached global, so this cannot be stale regardless of where the poller is in its cycle.

- [ ] **Step 4: Test 16 — the `spotifyHasTrack` argument**

Add a temporary **Core → Logic → Log** sub-action after the Execute C# Method step, logging `%spotifyHasTrack%`. Run `!song` both while playing and while idle.

Expected: `True` and `False` respectively — capitalised, because C# renders `bool`
via `ToString()`. If you branch on this value in a Streamer.bot logic sub-action,
compare against `True`, not `true`.

Remove the temporary sub-action afterward.

---

## Task 7: Documentation and pull request

**Files:**
- Modify: `README.md` — replace the Status and Setup sections
- Modify: `docs/superpowers/specs/2026-07-25-spotify-now-playing-design.md` — correct the Testing preamble

- [ ] **Step 1: Replace the README Status section**

Replace:

```markdown
## Status

**Design complete. Implementation pending.**
```

with:

```markdown
## Status

**Working.**
```

- [ ] **Step 2: Replace the README Setup section**

Replace the placeholder Setup section with:

```markdown
## Setup

### 1. Register a Spotify app

At [developer.spotify.com/dashboard](https://developer.spotify.com/dashboard),
on a **Premium** account:

- Redirect URI: `http://127.0.0.1:8975/callback/` — exactly, trailing slash included
- Select **Web API**
- Copy the Client ID and Client Secret

### 2. Create three Streamer.bot actions

**Spotify Setup** — no trigger, run once by hand:

1. Set Argument `spotifyClientId` to your Client ID
2. Set Argument `spotifyClientSecret` to your Client Secret
3. Execute C# Code — paste [`src/SpotifySetup.cs`](src/SpotifySetup.cs)

**Spotify Now Playing** — trigger: Streamer.bot Started:

1. Execute C# Code — paste [`src/SpotifyNowPlaying.cs`](src/SpotifyNowPlaying.cs),
   and **set the Name field to `SpotifyNowPlaying`**

The Name is required. Without it the code block will not appear in the
Execute C# Method dropdown below.

**Song Command** — trigger: Twitch command `!song`:

1. Execute C# Method — code block `SpotifyNowPlaying`, method `CurrentSong`
2. Send Message — `%currentSongDisplay%`

### 3. Authorize

Run the Spotify Setup action once. A browser opens; approve the request. The
refresh token is stored and setup never needs running again unless you revoke
access.

## Tuning

`MaxPollMs` in `src/SpotifyNowPlaying.cs` is the only dial. It caps how long the
poller sleeps, which sets how quickly a skip is noticed:

| Value | Requests/hour | Skip noticed within |
| --- | --- | --- |
| `10000` | ~360 | 10s |
| `5000` (default) | ~720 | 5s |
| `3000` | ~1200 | 3s |

Track *endings* are detected within about a second regardless — the poller reads
`duration_ms` and `progress_ms` and wakes at the boundary.
```

- [ ] **Step 3: Correct the spec's Testing preamble**

In the spec, replace:

```markdown
Automated testing is not practical — `CPHInline` compiles only inside Streamer.bot,
`CPH` has no public test harness, and the API requires live OAuth.
```

with:

```markdown
Automated testing is not practical. Streamer.bot injects the `CPH` object and the
`args` dictionary into the class at compile time, so neither file compiles
standalone without a codegen step that splices in a stub base class — scaffolding
not worth building for 230 lines. The API also requires live OAuth.

The one behavior manual observation cannot easily confirm is the clamped sleep
calculation, so the poller logs its computed interval each cycle via `LogDebug`.
```

- [ ] **Step 4: Verify the README support section survived**

```bash
grep -c "ko-fi.com/ktulue" README.md
```

Expected: `1`. If `0`, re-append the support block from the project convention.

- [ ] **Step 5: Commit**

```bash
git add README.md docs/superpowers/specs/2026-07-25-spotify-now-playing-design.md
git commit -m "docs: document setup and tuning, correct testing rationale"
```

- [ ] **Step 6: Push and open the pull request**

```bash
git push
gh pr create --base main --title "feat: minimal Spotify now-playing for Streamer.bot" --body "$(cat <<'EOF'
Replaces two over-built Spotify integrations with two files that do one thing:
announce the current track in chat when it changes, and answer `!song`.

## What this adds

- `src/SpotifySetup.cs` — one-time OAuth, run by hand
- `src/SpotifyNowPlaying.cs` — poller plus `!song` handler
- Design spec and implementation plan under `docs/superpowers/`

## Against the previous version

| | v1 | this |
| --- | --- | --- |
| Lines | ~1,740 across 3 actions | ~230 across 2 files |
| OAuth scopes | 12 | 1 |
| Globals | 15+ | 4 |
| Requests/hour | 3,600 | ~720 |
| DLL dependency | v2 only | none |

## v1 defects fixed

- Poll loop `return`ed instead of `continue`d, dying permanently when Spotify
  closed (`SpotifyAutoRunner_v1:83`)
- Token expiry checked *after* the request it was meant to protect (lines 88 vs 90–98)
- 401 responses logged but never triggered a refresh (lines 155–167)
- `204 No Content` treated as success, throwing on `JObject.Parse("")` once per second
- No null guard on `item` (line 104)
- Artists joined inconsistently — three in chat, one in the global (lines 106 vs 187)
- Token expiry stored as a local-time string at minute granularity (line 91)
- Access token persisted as a global, so two actions held copies that drifted

## Verification

No automated tests — Streamer.bot injects `CPH` and `args` at compile time, so
neither file compiles standalone. Verified against the 16 manual cases in the
spec, all passing, including the regression tests for the loop-death and
return-value defects.

🤖 Generated with [Claude Code](https://claude.com/claude-code)
EOF
)"
```

**Stop after the PR is open.** Do not merge.

---

## Self-Review

**Spec coverage.** Every spec section maps to a task: architecture and both file bodies → Tasks 1–2; polling strategy → Task 2 Step 1 plus Task 5 Step 4; error handling and all five HTTP outcomes → Task 2 Step 2; state and the four globals → Tasks 1–2; output format → Task 2; wiring → Task 3; dashboard setup → Task 3 Step 1; all 16 test cases → Tasks 4–6; import/export → deliberately deferred, restated below.

**Placeholders.** None. Every code step carries complete, pasteable code; every verification step states the exact expected output.

**Type consistency.** `NowPlaying` fields are written in `FetchNowPlaying()` and read in `Execute()` and `CurrentSong()` under identical names. `Display` is the single formatting path. `MinPollMs`/`MaxPollMs` are referenced in Task 2, Task 5 Step 4, and the README tuning table with matching values. The global names `spotifyClientId`, `spotifyClientSecret`, `spotifyRefreshToken`, `spotifyCurrentSong` match the spec's state table exactly. The arguments `currentSongDisplay` and `spotifyHasTrack` are set in `CurrentSong()` and consumed in Task 3 Step 4 and Task 6 Step 4.

**Known gap, by decision.** Import/export packaging is out of scope for this plan. Per the spec, it happens only after the code is verified working, so that a generated import string never carries unproven code. That is a follow-up task, not an omission.
