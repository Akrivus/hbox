using System;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public interface IYouTubeChatClient
{
    Task<string> ResolveChatAsync(string videoId, string apiKey, CancellationToken token);
    Task<JObject> ReadAsync(string chatId, string pageToken, string apiKey, CancellationToken token);
}

public sealed class YouTubeChatApiException : Exception
{
    public readonly string Reason;
    public readonly int StatusCode;
    public YouTubeChatApiException(int status, string reason) : base("YouTube API: " + reason)
    { StatusCode = status; Reason = reason; }
}

public sealed class YouTubeChatClient : IYouTubeChatClient, IDisposable
{
    private readonly HttpClient http;
    public YouTubeChatClient() : this(new HttpClientHandler()) { }
    public YouTubeChatClient(HttpMessageHandler handler) { http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) }; }

    public async Task<string> ResolveChatAsync(string videoId, string apiKey, CancellationToken token)
    {
        var page = await GetAsync("videos?part=liveStreamingDetails&id=" + Uri.EscapeDataString(videoId), apiKey, token);
        return (string)page["items"]?.First?["liveStreamingDetails"]?["activeLiveChatId"];
    }

    public Task<JObject> ReadAsync(string chatId, string pageToken, string apiKey, CancellationToken token) =>
        GetAsync("liveChat/messages?part=id,snippet,authorDetails&maxResults=2000&liveChatId=" + Uri.EscapeDataString(chatId) +
            (string.IsNullOrWhiteSpace(pageToken) ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken)), apiKey, token);

    private async Task<JObject> GetAsync(string path, string apiKey, CancellationToken token)
    {
        // Never expose the request URI or Google's raw error message in diagnostics: either can contain a key.
        using (var response = await http.GetAsync("https://www.googleapis.com/youtube/v3/" + path + "&key=" + Uri.EscapeDataString(apiKey), token))
        {
            var body = await response.Content.ReadAsStringAsync();
            JObject json;
            using (var reader = new JsonTextReader(new StringReader(body)) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 })
                json = JObject.Load(reader);
            if (!response.IsSuccessStatusCode)
            {
                var reason = (string)json["error"]?["errors"]?.First?["reason"] ?? "http" + (int)response.StatusCode;
                if (!Regex.IsMatch(reason, "^[A-Za-z0-9_]{1,80}$")) reason = "http" + (int)response.StatusCode;
                throw new YouTubeChatApiException((int)response.StatusCode, reason);
            }
            return json;
        }
    }

    public static bool TryVideoId(string value, out string videoId)
    {
        videoId = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http") || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.Host.ToLowerInvariant();
        if (host == "youtu.be" || host == "www.youtu.be") videoId = uri.AbsolutePath.Trim('/');
        else if (host == "youtube.com" || host == "www.youtube.com" || host == "m.youtube.com" || host == "music.youtube.com")
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length == 2 && (segments[0] == "live" || segments[0] == "embed" || segments[0] == "shorts")) videoId = segments[1];
            else if (uri.AbsolutePath.TrimEnd('/') == "/watch")
                foreach (var pair in uri.Query.TrimStart('?').Split('&'))
                {
                    var parts = pair.Split(new[] { '=' }, 2);
                    if (parts.Length == 2 && parts[0] == "v") videoId = Uri.UnescapeDataString(parts[1]);
                }
        }
        if (Regex.IsMatch(videoId ?? "", "^[A-Za-z0-9_-]{11}$")) return true;
        videoId = null; return false;
    }
    public void Dispose() => http.Dispose();
}
