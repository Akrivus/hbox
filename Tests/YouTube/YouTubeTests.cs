using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public static class YouTubeTests
{
    private static int checks;
    private const string Video = "abcDEF_12-3";
    private static readonly string Root = Path.GetFullPath("Temp/YouTubeTests/" + Guid.NewGuid().ToString("N"));
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
    private static void Reject(Action work) { try { work(); } catch (ArgumentException) { checks++; return; } throw new Exception("Expected validation failure."); }
    private static JObject Page(string id = "msg-1", string text = "Can Honduras join?", string next = "page-2", int interval = 5000) => new JObject {
        ["nextPageToken"] = next, ["pollingIntervalMillis"] = interval,
        ["items"] = new JArray(new JObject { ["id"] = id, ["snippet"] = new JObject {
            ["type"] = "textMessageEvent", ["publishedAt"] = "2026-12-06T12:00:00Z", ["textMessageDetails"] = new JObject { ["messageText"] = text } },
            ["authorDetails"] = new JObject { ["channelId"] = "viewer-channel", ["displayName"] = "Viewer @everyone", ["profileImageUrl"] = "https://yt3.ggpht.com/viewer-photo" } }) };
    private static YouTubeConfigs Settings() => new YouTubeConfigs { EnableChatIntake = true, ApiKey = "private-test-key", ChatDiscordChannelId = "1234567890" };

    public static async Task Main()
    {
        await ClusterTests.Run();
        await YouTubeReplyTests.Run();
        Directory.CreateDirectory(Root);
        foreach (var url in new[] { "https://www.youtube.com/watch?v=" + Video + "&t=2", "https://youtu.be/" + Video + "?si=x", "https://www.youtube.com/live/" + Video, "https://m.youtube.com/watch?v=" + Video, "https://youtube.com/embed/" + Video })
            Check(YouTubeChatClient.TryVideoId(url, out var id) && id == Video, "Supported stream URL.");
        foreach (var url in new[] { "https://youtube.com.evil.test/watch?v=" + Video, "https://evil.test/watch?v=" + Video, "https://youtube.com/@polbots/live", "javascript:alert(1)", "https://youtube.com/watch?v=../x", "https://name@youtube.com/watch?v=" + Video })
            Check(!YouTubeChatClient.TryVideoId(url, out _), "Reject unsupported stream URL.");
        var invalid = Settings(); invalid.ChatPollIntervalSeconds = 5; Reject(invalid.ValidateChatIntake);
        invalid = Settings(); invalid.ChatDiscordChannelId = "#polbots"; Reject(invalid.ValidateChatIntake);
        new YouTubeConfigs().ValidateChatIntake(); checks++;
        var productionSettings = Settings(); productionSettings.EnableChatPitches = true;
        productionSettings.ChatClusterIdleSeconds = 30; productionSettings.ChatPitchMinimumIntervalSeconds = 120;
        productionSettings.ChatPitchApprovalScore = 3; productionSettings.EnableChatReactions = true;
        productionSettings.ValidateChatIntake(); checks++;
        productionSettings.ChatPitchDiscordChannelId = " "; productionSettings.ValidateChatIntake(); checks++;
        productionSettings.ChatPitchDiscordChannelId = "#raw-chat"; Reject(productionSettings.ValidateChatIntake);
        Check(YouTubeConfigs.TryWebhookUrl("https://discord.com/api/webhooks/1234567890/fake-token", out var webhook) && webhook == "https://discord.com/api/v10/webhooks/1234567890/fake-token", "Copied Discord webhook URLs normalize to the supported API route.");
        Check(!YouTubeConfigs.TryWebhookUrl("https://evil.example/api/webhooks/1234567890/token", out _) && !YouTubeConfigs.TryWebhookUrl("http://discord.com/api/webhooks/1234567890/token", out _), "Webhook credentials can only be sent to HTTPS Discord endpoints.");
        var registered = new[] { "polbots-default", "pbnn-default", "polbots-soccer-mode" };
        Check(new YouTubeConfigs().ChatPitchGeneratorSlug == "default", "Omitted pitch target defaults to active-scene resolution.");
        Check(YouTubeConfigs.ResolveGeneratorSlug("default", "pbnn", registered) == "pbnn-default", "Default resolves by active context, not the first loaded generator.");
        Check(YouTubeConfigs.ResolveGeneratorSlug(" DEFAULT ", "polbots", registered) == "polbots-default", "Default alias ignores casing and surrounding whitespace.");
        Check(YouTubeConfigs.ResolveGeneratorSlug("polbots-soccer-mode", "pbnn", registered) == "polbots-soccer-mode", "Explicit full slugs can select a different named generator.");
        Check(YouTubeConfigs.ResolveGeneratorSlug("default", null, registered) == null && YouTubeConfigs.ResolveGeneratorSlug("default", "missing", registered) == null, "Missing active context/default does not pick an unrelated loaded show.");
        Check(YouTubeConfigs.ResolveGeneratorSlug("pbnn-default", null, registered) == "pbnn-default", "Explicit targets work even before a current scene is selected.");
        Check(YouTubeConfigs.ResolveGeneratorSlug("missing-default", "polbots", registered) == null, "Unavailable explicit targets remain unresolved.");

        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var path = Path.Combine(Root, "archive"); var store = new YouTubeChatStore(path); var api = new FakeClient();
        var collector = new YouTubeChatCollector(store, api, () => now); var settings = Settings();
        api.Page["offlineAt"] = JValue.CreateNull();
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(api.Resolves == 1 && api.Reads == 1 && store.Count == 1 && store.PendingCount == 1, "Collect and persist before delivery.");
        Check(new YouTubeChatStore(path).Recent()[0].authorProfileImageUrl == "https://yt3.ggpht.com/viewer-photo", "Viewer avatar is captured and survives restart for webhook identity.");
        Check(store.Cursor.pageToken == "page-2" && store.Cursor.nextPollAtUtc == now.AddSeconds(60), "Commit token and conservative cadence.");
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(api.Reads == 1, "Never poll before the scheduled time.");
        now = now.AddSeconds(60); api.Page = Page("msg-1", "Can Honduras join?", "page-3", 180000);
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(store.Count == 1 && api.LastToken == "page-2" && store.Cursor.nextPollAtUtc == now.AddMinutes(3), "Deduplicate and honor longer server wait.");
        var attempts = 0;
        await collector.DeliverAsync(settings, (m,c,t) => { attempts++; throw new IOException("private credential must not be archived"); }, CancellationToken.None);
        Check(store.PendingCount == 1 && store.Recent()[0].deliveryAttempts == 1 && !store.Recent()[0].deliveryError.Contains("private credential"), "Failed Discord delivery stays durable without secret error text.");
        var restarted = new YouTubeChatStore(path); collector = new YouTubeChatCollector(restarted, api, () => now);
        await collector.DeliverAsync(settings, (m,c,t) => { attempts++; return Task.FromResult("discord-1"); }, CancellationToken.None);
        Check(attempts == 1, "Delivery backoff survives restart.");
        now = now.AddSeconds(5);
        await collector.DeliverAsync(settings, (m,c,t) => { attempts++; Check(m.text == "Can Honduras join?" && c == settings.ChatDiscordChannelId, "Original message and configured destination."); return Task.FromResult("discord-1"); }, CancellationToken.None);
        Check(restarted.PendingCount == 0 && new YouTubeChatStore(path).Recent()[0].discordMessageId == "discord-1", "Confirmed receipt survives restart.");
        await collector.DeliverAsync(settings, (m,c,t) => { attempts++; return Task.FromResult("unexpected"); }, CancellationToken.None);
        Check(attempts == 2, "Confirmed messages are not sent twice.");
        var multilingual = Page("msg-2", "¿Puede participar Honduras? Привет 🌍", "page-4");
        multilingual["items"].Last.AddAfterSelf(new JObject { ["id"] = "system", ["snippet"] = new JObject { ["type"] = "newSponsorEvent" } });
        Check(restarted.Capture(Video, "chat", multilingual, now) == 1 && restarted.Recent().Any(m => m.text.Contains("Привет")), "Natural requests and Unicode survive without keyword filtering; system events excluded.");
        var super = new JObject { ["items"] = new JArray(new JObject { ["id"] = "paid", ["snippet"] = new JObject {
            ["type"] = "superChatEvent", ["superChatDetails"] = new JObject { ["userComment"] = "Please invite France" } } }) };
        Check(restarted.Capture(Video, "chat", super, now) == 1, "Super Chat user comments captured.");
        now = restarted.Cursor.nextPollAtUtc;
        api.Failure = new YouTubeChatApiException(400, "invalidPageToken");
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(restarted.Cursor.pageToken == null && restarted.Count == 3, "Expired continuation resets without deleting saved messages.");
        now = restarted.Cursor.nextPollAtUtc; api.Failure = new YouTubeChatApiException(403, "quotaExceeded");
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(restarted.Cursor.nextPollAtUtc == now.AddHours(1) && collector.CollectionStatus.Contains("quotaExceeded"), "Quota failures back off visibly.");
        var recovered = new YouTubeChatCollector(new YouTubeChatStore(path), api, () => now);
        var diagnostic = JObject.FromObject(recovered.LastError);
        Check(recovered.CollectionStatus.Contains("quotaExceeded") && diagnostic.Value<string>("stage") == "read chat" && diagnostic.Value<int>("httpStatus") == 403, "API error cause and failing stage survive restart.");
        Check(restarted.Cursor.nextPollAtUtc == now.AddHours(1), "Reading saved diagnostic state preserves server retry delay.");
        recovered.RetryFailedRead(); api.Failure = null;
        await recovered.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(recovered.LastError == null && recovered.CollectionStatus == "Collecting YouTube chat", "Explicit retry runs a failed read promptly and clears resolved errors.");
        api.Failure = null; api.Page = Page("new-stream");
        await collector.CollectAsync(settings, "https://youtube.com/watch?v=ZYX98765432", CancellationToken.None);
        Check(restarted.Cursor.videoId == "ZYX98765432" && api.Resolves == 2 && restarted.Count == 4, "Changing /stream rebinds immediately despite prior backoff.");
        var reads = api.Reads; settings.EnableChatIntake = false;
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        await collector.DeliverAsync(settings, (m,c,t) => throw new Exception("Should be disabled"), CancellationToken.None);
        Check(api.Reads == reads && collector.DeliveryStatus == "Disabled", "Disable stops collection and sending.");
        settings.EnableChatIntake = true; settings.ApiKey = "";
        await collector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(api.Reads == reads && collector.CollectionStatus.Contains("ApiKey"), "Missing key requires setup without network calls.");
        settings = Settings(); api.Failure = new OperationCanceledException(); now = restarted.Cursor.nextPollAtUtc;
        var cancel = new CancellationTokenSource(); cancel.Cancel();
        try { await collector.CollectAsync(settings, "https://youtu.be/" + Video, cancel.Token); } catch (OperationCanceledException) { checks++; }
        api.Failure = null;
        var resolutionFailure = new FakeClient { ResolveFailure = new YouTubeChatApiException(403, "forbidden", "API_KEY_SERVICE_BLOCKED") };
        var diagnosisCollector = new YouTubeChatCollector(new YouTubeChatStore(Path.Combine(Root, "api-diagnosis")), resolutionFailure, () => now);
        await diagnosisCollector.CollectAsync(Settings(), "https://youtu.be/" + Video, CancellationToken.None);
        diagnostic = JObject.FromObject(diagnosisCollector.LastError);
        Check(diagnostic.Value<string>("stage") == "resolve video" && diagnostic.Value<string>("detailReason") == "API_KEY_SERVICE_BLOCKED" && diagnostic.Value<string>("hint").Contains("YouTube Data API v3"), "Google service restriction gets a specific safe diagnostic before chat reading.");

        // Failure during message persistence must not advance the token past an unsaved request.
        var blockedPath = Path.Combine(Root, "blocked"); Directory.CreateDirectory(blockedPath); File.WriteAllText(Path.Combine(blockedPath, "messages"), "not a directory");
        var blocked = new YouTubeChatStore(blockedPath); var blockedCollector = new YouTubeChatCollector(blocked, api, () => now);
        await blockedCollector.CollectAsync(settings, "https://youtu.be/" + Video, CancellationToken.None);
        Check(blocked.Cursor.pageToken == null && blocked.Count == 0, "Disk failure never commits a continuation token.");

        var corrupt = Path.Combine(Root, "corrupt"); Directory.CreateDirectory(corrupt); File.WriteAllText(Path.Combine(corrupt, "cursor.json"), "broken");
        try { new YouTubeChatStore(corrupt); throw new Exception("Expected corrupt store rejection"); } catch (JsonException) { checks++; }
        var idleStore = new YouTubeChatStore(Path.Combine(Root, "idle")); var idleApi = new FakeClient { ChatId = null };
        var idle = new YouTubeChatCollector(idleStore, idleApi, () => now);
        await idle.CollectAsync(Settings(), "https://youtu.be/" + Video, CancellationToken.None);
        Check(idleStore.Count == 0 && idleStore.Cursor.nextPollAtUtc == now.AddMinutes(5), "Missing active chat schedules rediscovery.");
        await idle.CollectAsync(Settings(), "https://youtu.be/" + Video, CancellationToken.None);
        Check(idleApi.Resolves == 1, "No-active-chat state avoids repeated video lookups.");
        now = idleStore.Cursor.nextPollAtUtc; idleApi.ChatId = "new-chat"; idleApi.Page = Page(); idleApi.Page["offlineAt"] = now.ToString("O");
        await idle.CollectAsync(Settings(), "https://youtu.be/" + Video, CancellationToken.None);
        Check(idleStore.Count == 1 && idleStore.Cursor.liveChatId == null && idleStore.Cursor.nextPollAtUtc == now.AddMinutes(5), "Final page is saved before ended-chat rediscovery.");
        using (var finishing = new CancellationTokenSource())
        {
            await idle.DeliverAsync(Settings(), (m,c,t) => { finishing.Cancel(); return Task.FromResult("confirmed-before-reload"); }, finishing.Token);
            Check(idleStore.PendingCount == 0, "Confirmed delivery is recorded even if a reload cancels subsequent work.");
        }
        await Transport();
        await RuntimeSetup();
        Console.WriteLine($"PASS: {checks} YouTube collection, archive, delivery, transport and lifecycle checks.");
    }

    private static async Task Transport()
    {
        var handler = new MockHttp(); using var client = new YouTubeChatClient(handler);
        handler.Body = "{\"items\":[{\"liveStreamingDetails\":{\"activeLiveChatId\":\"chat-id\"}}]}";
        Check(await client.ResolveChatAsync(Video, " key&secret \r\n", CancellationToken.None) == "chat-id" && handler.LastUrl.Contains("key=key%26secret"), "Video lookup trims pasted credential whitespace and encodes the key.");
        handler.Body = "{\"items\":[]}";
        try { await client.ResolveChatAsync(Video, "key", CancellationToken.None); throw new Exception("Expected missing video error."); }
        catch (YouTubeChatApiException error) { Check(error.StatusCode == 404 && error.Reason == "videoNotFound", "Unavailable video is distinguished from a valid video without active chat."); }
        handler.Body = Page().ToString(); await client.ReadAsync("chat+/", "cursor&x", "key", CancellationToken.None);
        Check(handler.LastUrl.Contains("pageToken=cursor%26x") && handler.LastUrl.Contains("maxResults=2000"), "Continuation and bounded message batch.");
        handler.Status = HttpStatusCode.Forbidden; handler.Body = "{\"error\":{\"message\":\"DO NOT LOG private key\",\"errors\":[{\"reason\":\"keyInvalid\"}]}}";
        try { await client.ReadAsync("chat", null, "secret", CancellationToken.None); } catch (YouTubeChatApiException error) { Check(error.Reason == "keyInvalid" && !error.Message.Contains("private key"), "Errors expose reason codes only."); }
        handler.Body = "{\"error\":{\"message\":\"DO_NOT_LEAK\",\"errors\":[{\"reason\":\"forbidden\"}],\"details\":[{\"reason\":\"API_KEY_HTTP_REFERRER_BLOCKED\",\"metadata\":{\"api_key\":\"DO_NOT_LEAK\"}}]}}";
        try { await client.ReadAsync("chat", null, "secret", CancellationToken.None); throw new Exception("Expected restricted key error."); }
        catch (YouTubeChatApiException error) { Check(error.DetailReason == "API_KEY_HTTP_REFERRER_BLOCKED" && !error.ToString().Contains("DO_NOT_LEAK") && YouTubeChatCollector.ErrorHint(error.DetailReason).Contains("browser-referrer"), "Structured Google restrictions are reported without error-message or metadata secrets."); }
        handler.Status = HttpStatusCode.BadGateway; handler.Body = "<html>PRIVATE_PROXY_DETAILS</html>";
        try { await client.ReadAsync("chat", null, "secret", CancellationToken.None); throw new Exception("Expected gateway error."); }
        catch (YouTubeChatApiException error) { Check(error.StatusCode == 502 && error.Reason == "http502" && !error.ToString().Contains("PRIVATE_PROXY"), "Non-JSON gateway failures retain HTTP status without exposing their body."); }
    }

    private static Task RuntimeSetup()
    {
        UnityEngine.Application.persistentDataPath = Path.Combine(Root, "runtime");
        ConfigManager.Config = new YouTubeConfigs(); var runtime = new YouTubeChatIntake();
        void Invoke(string name) => typeof(YouTubeChatIntake).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(runtime, null);
        Invoke("Start"); Invoke("Update");
        Check(JObject.FromObject(YouTubeChatIntake.Snapshot).Value<bool>("enabled") == false, "Runtime remains idle by default.");
        ConfigManager.Config = Settings(); ConfigManager.Config.ApiKey = ""; ConfigManager.Refresh(); Invoke("Update");
        Check(JObject.FromObject(YouTubeChatIntake.Snapshot).Value<bool>("enabled") && !JObject.FromObject(YouTubeChatIntake.Snapshot).ToString().Contains("private-test-key"), "Config reload enables intake and snapshot excludes credentials.");
        var stream = DiscordPremiereState.Open(Path.Combine(UnityEngine.Application.persistentDataPath, "hbox-discord-premieres.json"));
        stream.SetStreamUrl("https://youtu.be/" + Video);
        ConfigManager.Config = Settings(); ConfigManager.Config.EnableChatPitches = true; ConfigManager.Config.ChatClusterIdleSeconds = 5;
        ConfigManager.Refresh();
        var invalidSnapshot = JObject.FromObject(YouTubeChatIntake.Snapshot);
        Check(!invalidSnapshot.Value<bool>("enabled") && invalidSnapshot.Value<bool>("hasApiKey") && invalidSnapshot.Value<bool>("apiKeyStatusKnown") &&
            invalidSnapshot.Value<string>("collectionStatus").Contains("ChatClusterIdleSeconds") && !invalidSnapshot.ToString().Contains("private-test-key"),
            "Validation errors identify the field without falsely reporting the configured key missing or exposing it.");
        ConfigManager.Config.ChatClusterIdleSeconds = 30; ConfigManager.Refresh();
        Check(JObject.FromObject(YouTubeChatIntake.Snapshot).Value<bool>("enabled"), "Thirty-second cluster idle setting recovers intake on refresh.");
        ConfigManager.Config.EnableChatTopicReplies = true; ConfigManager.Refresh();
        var replySnapshot = JObject.FromObject(YouTubeChatIntake.Snapshot);
        Check(replySnapshot.Value<bool>("enabled") && replySnapshot.Value<string>("topicReplyStatus").Contains("ChatReplyChannelId"),
            "Invalid reply setup is visible without disabling existing intake or pitching.");
        ConfigManager.Config.ChatReplyChannelId = "UCaaaaaaaaaaaaaaaaaaaaaa"; ConfigManager.Refresh();
        Check(JObject.FromObject(YouTubeChatIntake.Snapshot).Value<string>("topicReplyStatus").Contains("Waiting for an active"),
            "Correcting reply settings clears the reply-only setup error.");
        ConfigManager.Config = null; ConfigManager.Refresh();
        Check(!JObject.FromObject(YouTubeChatIntake.Snapshot).Value<bool>("enabled"), "Removing shared config disables on refresh.");
        Invoke("OnDestroy"); ConfigManager.Refresh(); checks++;
        var runtimeStore = new YouTubeChatStore(Path.Combine(UnityEngine.Application.persistentDataPath, "youtube-chat"));
        var nextRetry = DateTimeOffset.UtcNow.AddHours(1);
        runtimeStore.SetCursor(new YouTubeChatCursor { videoId = Video, liveChatId = "chat", nextPollAtUtc = nextRetry,
            errorReason = "quotaExceeded", errorStatusCode = 403, errorStage = "read chat" });
        ConfigManager.Config = Settings(); runtime = new YouTubeChatIntake(); Invoke("Start");
        var snapshot = JObject.FromObject(YouTubeChatIntake.Snapshot);
        Check(snapshot["lastError"].Value<string>("reason") == "quotaExceeded" && new YouTubeChatStore(Path.Combine(UnityEngine.Application.persistentDataPath, "youtube-chat")).Cursor.nextPollAtUtc == nextRetry, "Runtime startup preserves persisted failure diagnostics and backoff despite loading a key for the first time.");
        Check(snapshot.Value<bool>("configFound") && snapshot.Value<string>("configuredVideoId") == Video && snapshot.Value<string>("configPath").EndsWith("hbox.json"), "Runtime diagnostics identify the exact config file and stream video without returning credentials.");
        ConfigManager.Refresh();
        Check(new YouTubeChatStore(Path.Combine(UnityEngine.Application.persistentDataPath, "youtube-chat")).Cursor.nextPollAtUtc == default, "Admin refresh retries a known failure immediately without waiting for saved backoff.");
        Invoke("OnDestroy");
        return Task.CompletedTask;
    }
    private sealed class FakeClient : IYouTubeChatClient
    {
        public int Resolves, Reads; public string LastToken; public string ChatId = "chat-A"; public JObject Page = YouTubeTests.Page(); public Exception Failure, ResolveFailure;
        public Task<string> ResolveChatAsync(string video, string key, CancellationToken token) { Resolves++; if (ResolveFailure != null) throw ResolveFailure; return Task.FromResult(ChatId); }
        public Task<JObject> ReadAsync(string chat, string page, string key, CancellationToken token) { Reads++; LastToken = page; if (Failure != null) throw Failure; return Task.FromResult((JObject)Page.DeepClone()); }
    }
    private sealed class MockHttp : HttpMessageHandler
    {
        public string Body; public string LastUrl; public HttpStatusCode Status = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { LastUrl = request.RequestUri.AbsoluteUri; return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) }); }
    }
}
