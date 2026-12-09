using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

public interface IYouTubeChatReplyClient
{
    Task PrepareAsync(YouTubeConfigs config, CancellationToken token);
    Task<string> SendAsync(string liveChatId, string text, CancellationToken token);
    void Reset();
}
public sealed class YouTubeChatReplyException : Exception
{
    public string Reason { get; }
    public YouTubeChatReplyException(string reason) : base("YouTube chat reply: " + reason) { Reason = reason; }
}
public sealed class YouTubeChatReplyClient : IYouTubeChatReplyClient, IDisposable
{
    private readonly HttpClient http;
    private string accessToken;
    private string identity;
    private string configuration;
    private DateTimeOffset expiresAt;
    public YouTubeChatReplyClient() : this(new HttpClientHandler()) { }
    public YouTubeChatReplyClient(HttpMessageHandler handler) { http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) }; }
    public void Reset() { accessToken = identity = configuration = null; expiresAt = default; }
    public async Task PrepareAsync(YouTubeConfigs config, CancellationToken token)
    {
        config.ValidateTopicReplies();
        var key = Path.GetFullPath(config.ChatReplyOAuthCredentialsPath) + "\n" + config.ChatReplyChannelId;
        if (configuration == key && identity == config.ChatReplyChannelId && expiresAt > DateTimeOffset.UtcNow.AddSeconds(60)) return;
        Reset();
        JObject credentials;
        try { credentials = JObject.Parse(File.ReadAllText(config.ChatReplyOAuthCredentialsPath)); }
        catch (Exception) { throw new YouTubeChatReplyException("OAuth credentials file could not be read"); }
        if ((string)credentials["type"] != "authorized_user" || string.IsNullOrWhiteSpace((string)credentials["client_id"]) ||
            string.IsNullOrWhiteSpace((string)credentials["client_secret"]) || string.IsNullOrWhiteSpace((string)credentials["refresh_token"]))
            throw new YouTubeChatReplyException("OAuth credentials file must contain authorized_user client credentials and a refresh token");
        using var refresh = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "refresh_token", ["client_id"] = (string)credentials["client_id"],
                ["client_secret"] = (string)credentials["client_secret"], ["refresh_token"] = (string)credentials["refresh_token"] })
        };
        var grant = await ReadAsync(refresh, token);
        var candidate = (string)grant["access_token"];
        var seconds = (int?)grant["expires_in"] ?? 0;
        if (string.IsNullOrWhiteSpace(candidate) || seconds <= 0) throw new YouTubeChatReplyException("OAuth refresh did not return a usable token");
        using var mine = new HttpRequestMessage(HttpMethod.Get, "https://youtube.googleapis.com/youtube/v3/channels?part=id&mine=true");
        mine.Headers.Authorization = new AuthenticationHeaderValue("Bearer", candidate);
        var channel = await ReadAsync(mine, token);
        var items = channel["items"] as JArray;
        if (items?.Count != 1 || (string)items[0]["id"] != config.ChatReplyChannelId)
            throw new YouTubeChatReplyException("OAuth account does not match ChatReplyChannelId; authorize the HBOX channel");
        token.ThrowIfCancellationRequested();
        accessToken = candidate; identity = config.ChatReplyChannelId; configuration = key;
        expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(seconds, 86400));
    }
    public async Task<string> SendAsync(string liveChatId, string text, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(identity)) throw new YouTubeChatReplyException("OAuth identity has not been verified");
        if (string.IsNullOrWhiteSpace(liveChatId) || string.IsNullOrWhiteSpace(text) || text.Length > 200)
            throw new YouTubeChatReplyException("Invalid chat reply destination or length");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://youtube.googleapis.com/youtube/v3/liveChat/messages?part=snippet,id");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(new JObject { ["snippet"] = new JObject { ["liveChatId"] = liveChatId,
            ["type"] = "textMessageEvent", ["textMessageDetails"] = new JObject { ["messageText"] = text } } }.ToString(), Encoding.UTF8, "application/json");
        var receipt = await ReadAsync(request, token);
        var id = (string)receipt["id"];
        if (string.IsNullOrWhiteSpace(id) || (string)receipt["snippet"]?["liveChatId"] != liveChatId)
            throw new YouTubeChatReplyException("YouTube did not return a matching reply receipt");
        return id;
    }
    private async Task<JObject> ReadAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await http.SendAsync(request, token);
        var body = await response.Content.ReadAsStringAsync(); token.ThrowIfCancellationRequested();
        JObject json = null;
        try { json = JObject.Parse(body); } catch (Newtonsoft.Json.JsonException) { }
        if (!response.IsSuccessStatusCode)
        {
            var error = json?["error"];
            var reason = error?.Type == JTokenType.String ? (string)error : (string)(error?["errors"] as JArray)?.First?["reason"];
            var allowed = new HashSet<string> { "invalid_grant", "invalid_client", "unauthorized_client", "access_denied", "forbidden",
                "insufficientPermissions", "quotaExceeded", "rateLimitExceeded", "liveChatEnded", "liveChatDisabled", "liveChatNotFound", "youtubeSignupRequired" };
            throw new YouTubeChatReplyException(reason != null && allowed.Contains(reason) ? reason : "HTTP " + (int)response.StatusCode);
        }
        return json ?? throw new YouTubeChatReplyException("YouTube returned an invalid reply response");
    }
    public void Dispose() => http.Dispose();
}
