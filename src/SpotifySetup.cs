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

            // "gs" prefix (Grandpa Spotify). Deliberately NOT the plain
            // spotify* names -- the Mustached_Maniac suite claims those and
            // may still be installed alongside this.
            CPH.SetGlobalVar("gsClientId", clientId, true);
            CPH.SetGlobalVar("gsClientSecret", clientSecret, true);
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
            // The body is not logged: it can hold a live access token.
            CPH.LogError("[Spotify Setup] Token response contained no refresh_token.");
            return false;
        }

        CPH.SetGlobalVar("gsRefreshToken", token.refresh_token, true);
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
