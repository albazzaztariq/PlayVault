using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PlayVault
{
    public sealed class RemotePlaylist { public string Id, Title, Description; public int ItemCount; }
    public sealed class RemoteItem { public string ItemId, VideoId, Title, Channel; public int Position; }
    public sealed class YouTubeException : Exception { public YouTubeException(string m) : base(m) { } }

    // Method: the parts of the YouTube Data API v3 this app uses: list your playlists and their videos, create a playlist, add / remove / move a
    //         video. Reads cost 1 quota unit per call (50 results each); every change costs 50 of the 10,000 units Google gives per day.
    // Inputs: a YouTubeAuth for the bearer token. Outputs: plain objects; errors become YouTubeException with a readable message.
    internal sealed class YouTubeApi
    {
        private const string Base = "https://www.googleapis.com/youtube/v3/";
        private static readonly HttpClient Http = new HttpClient();
        private readonly YouTubeAuth _auth;

        public YouTubeApi(YouTubeAuth auth) { _auth = auth; }

        public async Task<List<RemotePlaylist>> GetMyPlaylistsAsync()
        {
            var list = new List<RemotePlaylist>();
            string page = null;
            do
            {
                var doc = await SendAsync(HttpMethod.Get, "playlists?part=snippet,contentDetails&mine=true&maxResults=50" + (page != null ? "&pageToken=" + page : ""));
                foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
                    list.Add(new RemotePlaylist
                    {
                        Id = it.GetProperty("id").GetString(),
                        Title = it.GetProperty("snippet").GetProperty("title").GetString(),
                        Description = Str(it.GetProperty("snippet"), "description"),
                        ItemCount = it.GetProperty("contentDetails").GetProperty("itemCount").GetInt32(),
                    });
                page = doc.RootElement.TryGetProperty("nextPageToken", out var n) ? n.GetString() : null;
            } while (page != null);
            return list;
        }

        public async Task<List<RemoteItem>> GetPlaylistItemsAsync(string playlistId)
        {
            var list = new List<RemoteItem>();
            string page = null;
            do
            {
                var doc = await SendAsync(HttpMethod.Get, $"playlistItems?part=snippet&maxResults=50&playlistId={Uri.EscapeDataString(playlistId)}" + (page != null ? "&pageToken=" + page : ""));
                foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
                {
                    var sn = it.GetProperty("snippet");
                    list.Add(new RemoteItem
                    {
                        ItemId = it.GetProperty("id").GetString(),
                        VideoId = sn.GetProperty("resourceId").GetProperty("videoId").GetString(),
                        Title = Str(sn, "title"),
                        Channel = Str(sn, "videoOwnerChannelTitle"),
                        Position = sn.TryGetProperty("position", out var p) ? p.GetInt32() : list.Count,
                    });
                }
                page = doc.RootElement.TryGetProperty("nextPageToken", out var n) ? n.GetString() : null;
            } while (page != null);
            return list;
        }

        public async Task<string> CreatePlaylistAsync(string title)
        {
            var body = new { snippet = new { title }, status = new { privacyStatus = "private" } };
            var doc = await SendAsync(HttpMethod.Post, "playlists?part=snippet,status", body);
            return doc.RootElement.GetProperty("id").GetString();
        }

        /// <summary>Adds a video to a playlist (at the end, or at <paramref name="position"/>); returns the new playlist-item id.</summary>
        public async Task<string> AddAsync(string playlistId, string videoId, int? position = null)
        {
            var snippet = new Dictionary<string, object>
            {
                ["playlistId"] = playlistId,
                ["resourceId"] = new { kind = "youtube#video", videoId },
            };
            if (position != null) snippet["position"] = position.Value;
            var doc = await SendAsync(HttpMethod.Post, "playlistItems?part=snippet", new { snippet });
            return doc.RootElement.GetProperty("id").GetString();
        }

        /// <summary>Deletes a whole playlist on the signed-in YouTube account (cannot be undone).</summary>
        public async Task DeletePlaylistAsync(string playlistId) =>
            await SendAsync(HttpMethod.Delete, "playlists?id=" + Uri.EscapeDataString(playlistId));

        public async Task RemoveAsync(string playlistItemId) =>
            await SendAsync(HttpMethod.Delete, "playlistItems?id=" + Uri.EscapeDataString(playlistItemId));

        public async Task MoveAsync(string playlistItemId, string playlistId, string videoId, int position)
        {
            var body = new { id = playlistItemId, snippet = new { playlistId, resourceId = new { kind = "youtube#video", videoId }, position } };
            await SendAsync(HttpMethod.Put, "playlistItems?part=snippet", body);
        }

        // Sends one request. YouTube's servers sometimes answer 500 / 503 for a moment ("backendError"), so those are retried twice, with a
        // short pause, before giving up.
        private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object body = null)
        {
            for (int attempt = 1; ; attempt++)
            {
                var req = new HttpRequestMessage(method, Base + path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _auth.GetTokenAsync());
                if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                var resp = await Http.SendAsync(req);
                ApiUsage.Add(method == HttpMethod.Get ? 1 : 50);                 // what YouTube charges for this request (each retry is charged again)
                string text = await resp.Content.ReadAsStringAsync();
                if (resp.IsSuccessStatusCode) return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
                if ((int)resp.StatusCode >= 500 && attempt < 3) { Log.Write($"{(int)resp.StatusCode} on {path}, retry {attempt}"); await Task.Delay(1500 * attempt); continue; }
                Log.Write($"{(int)resp.StatusCode} on {path}: {text}");
                throw new YouTubeException(Friendly(resp.StatusCode, text) + "  [" + path.Split('?')[0] + "]");
            }
        }

        private static string Friendly(System.Net.HttpStatusCode code, string body)
        {
            try
            {
                using (var d = JsonDocument.Parse(body))
                {
                    var err = d.RootElement.GetProperty("error");
                    string reason = err.TryGetProperty("errors", out var es) && es.GetArrayLength() > 0 ? Str(es[0], "reason") : "";
                    string msg = Str(err, "message");
                    if (reason == "quotaExceeded" || reason == "rateLimitExceeded") return "YouTube's daily limit for this app is used up (it resets at midnight Pacific time). " + msg;
                    if (reason == "accessNotConfigured") return "The YouTube Data API v3 is not enabled for your Google Cloud project. " + msg;
                    return $"{(int)code}: {msg} ({reason})";
                }
            }
            catch { return $"{(int)code}: {body}"; }
        }

        private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
    }
}
