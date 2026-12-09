using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

// Network collection and Discord delivery are independent: an outage in one never discards the other side's work.
public sealed class YouTubeChatCollector
{
    private readonly YouTubeChatStore store;
    private readonly IYouTubeChatClient client;
    private readonly Func<DateTimeOffset> clock;
    public string CollectionStatus { get; private set; } = "Waiting for configuration";
    public string DeliveryStatus { get; private set; } = "No pending messages";
    public DateTimeOffset? LastPollAtUtc { get; private set; }
    public object LastError
    {
        get
        {
            var cursor = store.Cursor;
            return string.IsNullOrEmpty(cursor.errorReason) ? null : new
            { stage = cursor.errorStage, httpStatus = cursor.errorStatusCode, reason = cursor.errorReason,
                detailReason = cursor.errorDetailReason, hint = ErrorHint(cursor.errorDetailReason ?? cursor.errorReason) };
        }
    }

    public YouTubeChatCollector(YouTubeChatStore store, IYouTubeChatClient client, Func<DateTimeOffset> clock = null)
    {
        this.store = store; this.client = client; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        var cursor = store.Cursor;
        if (!string.IsNullOrEmpty(cursor.errorReason)) CollectionStatus = "Collection paused: " + (cursor.errorDetailReason ?? cursor.errorReason);
    }

    public void RetryFailedRead()
    {
        var cursor = store.Cursor;
        if (string.IsNullOrEmpty(cursor.errorReason)) return;
        cursor.nextPollAtUtc = default; store.SetCursor(cursor);
    }

    private static void ClearError(YouTubeChatCursor cursor)
    { cursor.errorReason = cursor.errorDetailReason = cursor.errorStage = null; cursor.errorStatusCode = null; }

    public async Task CollectAsync(YouTubeConfigs config, string streamUrl, CancellationToken token)
    {
        if (!config.EnableChatIntake) { CollectionStatus = "Disabled"; return; }
        if (string.IsNullOrWhiteSpace(config.ApiKey)) { CollectionStatus = "Add ApiKey to the shared youtube configuration"; return; }
        if (!YouTubeChatClient.TryVideoId(streamUrl, out var videoId))
        { CollectionStatus = "Set /stream to the YouTube broadcast video URL (watch, live, or youtu.be link)"; return; }
        var cursor = store.Cursor;
        if (cursor.videoId != videoId)
        {
            cursor = new YouTubeChatCursor { videoId = videoId };
            store.SetCursor(cursor);
        }
        if (clock() < cursor.nextPollAtUtc)
        {
            if (CollectionStatus == "Waiting for configuration" || CollectionStatus == "Disabled")
                CollectionStatus = "Waiting for the next scheduled YouTube chat read";
            return;
        }
        var stage = "resolve video";
        try
        {
            if (string.IsNullOrEmpty(cursor.liveChatId))
            {
                cursor.liveChatId = await client.ResolveChatAsync(videoId, config.ApiKey, token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(cursor.liveChatId))
                {
                    ClearError(cursor);
                    cursor.nextPollAtUtc = clock().AddMinutes(5); store.SetCursor(cursor);
                    CollectionStatus = "No active public chat; checking again in five minutes"; return;
                }
                cursor.pageToken = null;
                store.SetCursor(cursor);
            }
            stage = "read chat";
            var page = await client.ReadAsync(cursor.liveChatId, cursor.pageToken, config.ApiKey, token);
            token.ThrowIfCancellationRequested();
            if (!(page["items"] is JArray)) throw new InvalidDataException("YouTube chat response did not contain a message list.");
            var now = clock();
            stage = "save received messages";
            store.Capture(videoId, cursor.liveChatId, page, now, config.ChatReplyChannelId);
            stage = "validate chat continuation";
            var ended = !string.IsNullOrWhiteSpace((string)page["offlineAt"]);
            var next = (string)page["nextPageToken"];
            if (!ended && string.IsNullOrWhiteSpace(next)) throw new InvalidDataException("YouTube chat response did not contain a continuation token.");
            var serverMillis = page.Value<double?>("pollingIntervalMillis") ?? 0;
            if (double.IsNaN(serverMillis) || double.IsInfinity(serverMillis) || serverMillis < 0 || serverMillis > 86400000)
                throw new InvalidDataException("YouTube returned an invalid polling interval.");
            cursor.pageToken = next;
            cursor.nextPollAtUtc = now.AddSeconds(Math.Max(config.ChatPollIntervalSeconds, serverMillis / 1000));
            if (ended) { cursor.liveChatId = null; cursor.pageToken = null; cursor.nextPollAtUtc = now.AddMinutes(5); }
            ClearError(cursor);
            stage = "save chat continuation";
            store.SetCursor(cursor); // All received messages are durable before advancing.
            LastPollAtUtc = now;
            CollectionStatus = ended ? "Broadcast ended; waiting for an active chat" : "Collecting YouTube chat";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            var wait = TimeSpan.FromMinutes(1);
            if (error is YouTubeChatApiException api)
            {
                if (api.Reason == "invalidPageToken" || api.Reason == "pageTokenInvalid") cursor.pageToken = null;
                else if (api.Reason == "liveChatEnded" || api.Reason == "liveChatDisabled" || api.Reason == "liveChatNotFound" || api.Reason == "videoNotFound")
                { cursor.liveChatId = null; cursor.pageToken = null; wait = TimeSpan.FromMinutes(5); }
                else if (api.Reason == "quotaExceeded" || api.Reason == "dailyLimitExceeded") wait = TimeSpan.FromHours(1);
                else if (api.StatusCode == 400 || api.StatusCode == 401 || api.StatusCode == 403) wait = TimeSpan.FromMinutes(15);
            }
            cursor.errorStage = stage; cursor.errorReason = SafeError(error);
            cursor.errorStatusCode = (error as YouTubeChatApiException)?.StatusCode;
            cursor.errorDetailReason = (error as YouTubeChatApiException)?.DetailReason;
            cursor.nextPollAtUtc = clock().Add(wait); store.SetCursor(cursor);
            CollectionStatus = "Collection paused: " + (cursor.errorDetailReason ?? cursor.errorReason);
        }
    }

    public async Task DeliverAsync(YouTubeConfigs config, Func<YouTubeChatMessage, string, CancellationToken, Task<string>> send, CancellationToken token)
    {
        if (!config.EnableChatIntake) { DeliveryStatus = "Disabled"; return; }
        var message = store.NextDelivery(clock());
        if (message == null) { DeliveryStatus = store.PendingCount == 0 ? "All saved messages delivered" : "Waiting to retry Discord delivery"; return; }
        try
        {
            var postedId = await send(message, config.ChatDiscordChannelId, token);
            // A confirmed send must be receipted even when a reload canceled subsequent work.
            store.Delivered(message, config.ChatDiscordChannelId, postedId);
            DeliveryStatus = "Saved message sent to Discord";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            // Never archive exception text that could include bot credentials or request URLs.
            var safe = error is InvalidOperationException ? "Discord bot is not ready" : "Discord webhook delivery failed; check Manage Webhooks permission or ChatDiscordWebhookUrl and its channel";
            store.DeliveryFailed(message, clock(), safe); DeliveryStatus = safe;
        }
    }

    public static string SafeError(Exception error) => error is YouTubeChatApiException api ? api.Reason
        : error is InvalidDataException || error is Newtonsoft.Json.JsonException ? "invalid API response or archive data"
        : error is IOException || error is UnauthorizedAccessException ? "local archive write failed"
        : "network request failed or timed out";

    public static string ErrorHint(string reason)
    {
        switch (reason)
        {
            case "API_KEY_INVALID": case "keyInvalid": return "Check the YouTube API key in production hbox.json.";
            case "API_KEY_SERVICE_BLOCKED": case "SERVICE_DISABLED": case "accessNotConfigured":
                return "Enable YouTube Data API v3 on the key's Google Cloud project and allow that API in the key restrictions.";
            case "API_KEY_HTTP_REFERRER_BLOCKED": return "This background client cannot use a browser-referrer-restricted key; check its application restrictions.";
            case "API_KEY_IP_ADDRESS_BLOCKED": return "The key's allowed IP addresses must include production's public outbound IP.";
            case "quotaExceeded": case "dailyLimitExceeded": case "QUOTA_EXCEEDED": return "The project's YouTube quota is exhausted; check Google Cloud quota usage.";
            case "videoNotFound": return "The configured video is missing or inaccessible. Use /stream set with the current public broadcast's video URL.";
            case "forbidden": case "PERMISSION_DENIED": return "Check key restrictions and that this is an accessible public live chat; private/member-only chats require OAuth.";
            case "liveChatEnded": case "liveChatNotFound": case "liveChatDisabled": return "Check the current broadcast URL and whether its live chat is enabled.";
            case "local archive write failed": return "Check write access and free disk space for HBOx's saved YouTube archive.";
            default: return "Check the error stage and HTTP status. Network errors require testing connectivity from the production machine.";
        }
    }
}
