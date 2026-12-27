using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

public class CPHInline
{
    private const string Endpoint = "https://api.spotify.com/v1/me/player/currently-playing";
    private const string TokenUrl = "https://accounts.spotify.com/api/token";
    private const int MinPollMs = 3000;
    private const int MaxPollMs = 5000;

    // Read by an OBS Text (GDI+) source with "Read from file" enabled.
    // A file rather than the OBS websocket so the display survives OBS
    // restarts and websocket drops without the poller knowing about OBS.
    // Override with the action argument named below; the default sits next
    // to Streamer.bot so no machine-specific path lives in this file.
    private const string ObsPathArgument = "obsNowPlayingPath";
    private static readonly string DefaultObsNowPlayingPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "GrandpaSpotify", "NowPlaying.txt");

    // The poll timer and CurrentSong() run on the same instance from
    // different threads. Serializing refreshes stops both spending the same
    // refresh token at once, which could persist a stale one if Spotify
    // rotates it.
    private readonly object _tokenLock = new object();

    // Guards _pollTimer against Dispose() racing a poll that is re-arming it.
    private readonly object _pollLock = new object();

    private Timer _pollTimer;
    private bool _isFirstPoll;
    private HttpClient _http;
    private string _obsNowPlayingPath = DefaultObsNowPlayingPath;
    private string _lastObsText;
    private string _lastObsErrorLogged;
    private string _accessToken;
    private DateTime _tokenExpiresUtc;
    private string _lastTrackUri;
    private string _lastErrorLogged;
    private volatile bool _running;

    public void Init()
    {
        _http = new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);

        // Credentials are deliberately NOT cached here. Init() runs at
        // Streamer.bot startup, which can be before setup has ever stored
        // them -- caching would pin nulls for the life of the instance.
        _accessToken = null;
        _tokenExpiresUtc = DateTime.MinValue;
        _lastTrackUri = null;
        _lastErrorLogged = null;
        _lastObsText = null;
        _running = true;

        // Diagnostic read only -- deliberately not stored in a field, so the
        // credential-caching bug above cannot creep back in. Makes it visible
        // both that Init ran and whether setup has been completed yet.
        bool haveCredentials =
            !string.IsNullOrEmpty(CPH.GetGlobalVar<string>("gsRefreshToken", true))
            && !string.IsNullOrEmpty(CPH.GetGlobalVar<string>("gsClientId", true))
            && !string.IsNullOrEmpty(CPH.GetGlobalVar<string>("gsClientSecret", true));

        CPH.LogInfo("[Spotify] Init complete. Setup credentials present: " + haveCredentials);
    }

    public void Dispose()
    {
        _running = false;

        lock (_pollLock)
        {
            if (_pollTimer != null)
            {
                _pollTimer.Dispose();
                _pollTimer = null;
            }
        }

        // A stopped poller can no longer keep the overlay honest, so blank it
        // rather than leave a finished track on screen.
        WriteObsText("");
        CPH.LogInfo("[Spotify] Poller stopped.");
    }

    // Starts polling and returns at once. An earlier version looped inside
    // Execute(), which kept its action running forever: on exit Streamer.bot
    // waited for that action before calling Dispose(), Dispose() was the only
    // thing that ended the loop, and shutdown hung until the process was killed.
    public bool Execute()
    {
        lock (_pollLock)
        {
            if (_pollTimer != null)
            {
                CPH.LogInfo("[Spotify] Poller already running.");
                return true;
            }

            string configuredPath;
            if (CPH.TryGetArg(ObsPathArgument, out configuredPath) && !string.IsNullOrWhiteSpace(configuredPath))
            {
                _obsNowPlayingPath = configuredPath.Trim();
            }

            _isFirstPoll = true;
            _pollTimer = new Timer(PollOnce, null, 0, Timeout.Infinite);
        }

        CPH.LogInfo("[Spotify] Poller started. OBS file: " + _obsNowPlayingPath);
        return true;
    }

    // One-shot timer, re-armed at the end of each poll, so polls never
    // overlap however long a request takes.
    private void PollOnce(object timerState)
    {
        if (!_running)
        {
            return;
        }

        int sleepMs = MaxPollMs;

        try
        {
            NowPlaying now = FetchNowPlaying();

            if (now != null && now.HasTrack)
            {
                CPH.SetGlobalVar("gsCurrentSong", now.Display, false);
                WriteObsText(now.Display);

                if (now.Uri != _lastTrackUri)
                {
                    if (_isFirstPoll)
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
                _isFirstPoll = false;
            }
            else if (now != null)
            {
                CPH.SetGlobalVar("gsCurrentSong", "", false);
                WriteObsText("");
                _lastTrackUri = null;
                _isFirstPoll = false;
            }
        }
        catch (Exception ex)
        {
            // Deliberately broad: an exception escaping a timer callback
            // terminates the whole Streamer.bot process.
            LogOnce("[Spotify] Poll error: " + ex.Message);
        }

        lock (_pollLock)
        {
            if (_running && _pollTimer != null)
            {
                CPH.LogDebug("[Spotify] Next poll in " + sleepMs + "ms.");
                _pollTimer.Change(sleepMs, Timeout.Infinite);
            }
        }
    }

    private void WriteObsText(string text)
    {
        if (text == _lastObsText)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_obsNowPlayingPath));

            // Write to a temp file and swap it in, so OBS never reads a
            // half-written line mid-update.
            string tempPath = _obsNowPlayingPath + ".tmp";
            File.WriteAllText(tempPath, text, new UTF8Encoding(false));

            if (File.Exists(_obsNowPlayingPath))
            {
                File.Replace(tempPath, _obsNowPlayingPath, null);
            }
            else
            {
                File.Move(tempPath, _obsNowPlayingPath);
            }

            _lastObsText = text;
            _lastObsErrorLogged = null;
        }
        catch (IOException ex)
        {
            LogObsErrorOnce("[Spotify] Could not write OBS file: " + ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            LogObsErrorOnce("[Spotify] No permission to write OBS file: " + ex.Message);
        }
    }

    // Separate from LogOnce: every successful Spotify fetch resets that one,
    // which would let a persistent file error repeat on every poll.
    private void LogObsErrorOnce(string message)
    {
        if (message == _lastObsErrorLogged)
        {
            return;
        }

        _lastObsErrorLogged = message;
        CPH.LogWarn(message);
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
        lock (_tokenLock)
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpiresUtc.AddSeconds(-60))
            {
                return true;
            }

            return RefreshAccessToken();
        }
    }

    private bool RefreshAccessToken()
    {
        lock (_tokenLock)
        {
            return RefreshAccessTokenLocked();
        }
    }

    private bool RefreshAccessTokenLocked()
    {
        string refreshToken = CPH.GetGlobalVar<string>("gsRefreshToken", true);
        string clientId = CPH.GetGlobalVar<string>("gsClientId", true);
        string clientSecret = CPH.GetGlobalVar<string>("gsClientSecret", true);

        if (string.IsNullOrEmpty(refreshToken)
            || string.IsNullOrEmpty(clientId)
            || string.IsNullOrEmpty(clientSecret))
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
            Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId + ":" + clientSecret)));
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
            CPH.SetGlobalVar("gsRefreshToken", rotated, true);
            CPH.LogInfo("[Spotify] Refresh token rotated and stored.");
        }

        // _lastErrorLogged is deliberately not reset here. A refresh can
        // succeed while the next request still returns 401, and resetting
        // would re-log that warning on every poll.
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
