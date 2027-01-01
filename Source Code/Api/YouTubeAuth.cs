using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PlayVault
{
    // Method: signs you in to Google for the YouTube Data API using the standard "installed app" flow with PKCE. Your normal browser opens
    //         Google's sign-in page, Google sends the answer back to a one-time listener on this PC (127.0.0.1, random port), and the app trades
    //         that for an access token (about an hour) and a refresh token (kept encrypted with Windows DPAPI for your account in
    //         %APPDATA%\PlayVault\auth.bin). Google blocks this sign-in inside embedded browsers, which is why it uses the system browser.
    // Inputs: the OAuth client ID and secret you create in Google Cloud Console (Desktop app type). Outputs: bearer tokens for YouTubeApi.
    internal sealed class YouTubeAuth
    {
        private const string Scope = "https://www.googleapis.com/auth/youtube";
        private static readonly HttpClient Http = new HttpClient();
        private readonly Func<AppSettings> _settings;
        private string _accessToken; private DateTime _expires = DateTime.MinValue;
        private string _refreshToken;

        private static string TokenFile => Path.Combine(Store.Dir, "auth.bin");

        public YouTubeAuth(Func<AppSettings> settings)
        {
            _settings = settings;
            try
            {
                if (File.Exists(TokenFile))
                    _refreshToken = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) { Log.Write("auth load: " + ex.Message); }
        }

        public bool IsSignedIn => !string.IsNullOrEmpty(_refreshToken);

        public void SignOut()
        {
            _refreshToken = null; _accessToken = null; _expires = DateTime.MinValue;
            try { if (File.Exists(TokenFile)) File.Delete(TokenFile); } catch { }
        }

        public async Task SignInAsync()
        {
            var s = _settings();
            if (string.IsNullOrWhiteSpace(s.ClientId) || string.IsNullOrWhiteSpace(s.ClientSecret))
                throw new InvalidOperationException("Enter your Google client ID and client secret in Settings first.");

            int port = FreePort();
            string redirect = $"http://127.0.0.1:{port}/";
            string verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = Base64Url(RandomNumberGenerator.GetBytes(12));

            using (var listener = new HttpListener())
            {
                listener.Prefixes.Add(redirect);
                listener.Start();
                string url = "https://accounts.google.com/o/oauth2/v2/auth?response_type=code&access_type=offline&prompt=consent"
                    + $"&client_id={Uri.EscapeDataString(s.ClientId.Trim())}&redirect_uri={Uri.EscapeDataString(redirect)}&scope={Uri.EscapeDataString(Scope)}"
                    + $"&code_challenge={challenge}&code_challenge_method=S256&state={state}";
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                var ctxTask = listener.GetContextAsync();
                if (await Task.WhenAny(ctxTask, Task.Delay(TimeSpan.FromMinutes(3))) != ctxTask) throw new TimeoutException("Sign-in was not completed within 3 minutes.");
                var ctx = ctxTask.Result;
                string code = ctx.Request.QueryString["code"], error = ctx.Request.QueryString["error"], gotState = ctx.Request.QueryString["state"];
                string page = error == null && code != null
                    ? "<html><body style='font-family:sans-serif'><h3>Signed in.</h3>You can close this tab and go back to PlayVault.</body></html>"
                    : "<html><body style='font-family:sans-serif'><h3>Sign-in failed.</h3>" + WebUtility.HtmlEncode(error ?? "no code returned") + "</body></html>";
                byte[] bytes = Encoding.UTF8.GetBytes(page);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                ctx.Response.Close();
                if (error != null || code == null) throw new InvalidOperationException("Google said: " + (error ?? "no code returned"));
                if (gotState != state) throw new InvalidOperationException("Sign-in answer did not match the request.");

                await ExchangeAsync(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirect, ["code_verifier"] = verifier,
                    ["client_id"] = s.ClientId.Trim(), ["client_secret"] = s.ClientSecret.Trim(),
                });
            }
        }

        // a valid access token, refreshing it first if it is about to expire
        public async Task<string> GetTokenAsync()
        {
            if (!IsSignedIn) throw new InvalidOperationException("Not signed in to YouTube.");
            if (_accessToken != null && DateTime.UtcNow < _expires.AddMinutes(-2)) return _accessToken;
            var s = _settings();
            await ExchangeAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = _refreshToken, ["client_id"] = s.ClientId.Trim(), ["client_secret"] = s.ClientSecret.Trim(),
            });
            return _accessToken;
        }

        private async Task ExchangeAsync(Dictionary<string, string> form)
        {
            var resp = await Http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form));
            string body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                if (form["grant_type"] == "refresh_token") SignOut();            // the refresh token was revoked or expired: sign in again
                throw new InvalidOperationException("Google token request failed: " + body);
            }
            using (var doc = JsonDocument.Parse(body))
            {
                var r = doc.RootElement;
                _accessToken = r.GetProperty("access_token").GetString();
                _expires = DateTime.UtcNow.AddSeconds(r.GetProperty("expires_in").GetInt32());
                if (r.TryGetProperty("refresh_token", out var rt) && !string.IsNullOrEmpty(rt.GetString()))
                {
                    _refreshToken = rt.GetString();
                    Directory.CreateDirectory(Store.Dir);
                    File.WriteAllBytes(TokenFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(_refreshToken), null, DataProtectionScope.CurrentUser));
                }
            }
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            return port;
        }

        private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
