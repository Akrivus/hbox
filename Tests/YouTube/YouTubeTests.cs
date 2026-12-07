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
            ["authorDetails"] = new JObject { ["channelId"] = "viewer-channel", ["displayName"] = "Viewer @everyone" } }) };
    private static YouTubeConfigs Settings() => new YouTubeConfigs { EnableChatIntake = true, ApiKey = "private-test-key", ChatDiscordChannelId = "1234567890" };

    public static async Task Main()
    {
        await ClusterTests.Run();
        Directory.CreateDirectory(Root);
        foreach (var url in new[] { "https://www.youtube.com/watch?v=" + Video + "&t=2", "https://youtu.be/" + Video + "?si=x", "https://www.youtube.com/live/" + Video, "https://m.youtube.com/watch?v=" + Video, "https://youtube.com/embed/" + Video })
            Check(YouTubeChatClient.TryVideoId(url, out var id) && id == Video, "Supported stream URL.");
        foreach (var url in new[] { "https://youtube.com.evil.test/watch?v=" + Video, "https://evil.test/watch?v=" + Video, "https://youtube.com/@polbots/live", "javascript:alert(1)", "https://youtube.com/watch?v=../x", "https://name@youtube.com/watch?v=" + Video })
            Check(!YouTubeChatClient.TryVideoId(url, out _), "Reject unsupported stream URL.");
        var invalid = Settings(); invalid.ChatPollIntervalSeconds = 5; Reject(invalid.ValidateChatIntake);
        invalid = Settings(); invalid.ChatDiscordChannelId = "#polbots"; Reject(invalid.ValidateChatIntake);
        new YouTubeConfigs().ValidateChatIntake(); checks++;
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
        Check(await client.ResolveChatAsync(Video, "key&secret", CancellationToken.None) == "chat-id" && handler.LastUrl.Contains("key=key%26secret"), "Video lookup and encoded credential.");
        handler.Body = Page().ToString(); await client.ReadAsync("chat+/", "cursor&x", "key", CancellationToken.None);
        Check(handler.LastUrl.Contains("pageToken=cursor%26x") && handler.LastUrl.Contains("maxResults=2000"), "Continuation and bounded message batch.");
        handler.Status = HttpStatusCode.Forbidden; handler.Body = "{\"error\":{\"message\":\"DO NOT LOG private key\",\"errors\":[{\"reason\":\"keyInvalid\"}]}}";
        try { await client.ReadAsync("chat", null, "secret", CancellationToken.None); } catch (YouTubeChatApiException error) { Check(error.Reason == "keyInvalid" && !error.Message.Contains("private key"), "Errors expose reason codes only."); }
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
        ConfigManager.Config = null; ConfigManager.Refresh();
        Check(!JObject.FromObject(YouTubeChatIntake.Snapshot).Value<bool>("enabled"), "Removing shared config disables on refresh.");
        Invoke("OnDestroy"); ConfigManager.Refresh(); checks++;
        return Task.CompletedTask;
    }
    private sealed class FakeClient : IYouTubeChatClient
    {
        public int Resolves, Reads; public string LastToken; public string ChatId = "chat-A"; public JObject Page = YouTubeTests.Page(); public Exception Failure;
        public Task<string> ResolveChatAsync(string video, string key, CancellationToken token) { Resolves++; return Task.FromResult(ChatId); }
        public Task<JObject> ReadAsync(string chat, string page, string key, CancellationToken token) { Reads++; LastToken = page; if (Failure != null) throw Failure; return Task.FromResult((JObject)Page.DeepClone()); }
    }
    private sealed class MockHttp : HttpMessageHandler
    {
        public string Body; public string LastUrl; public HttpStatusCode Status = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { LastUrl = request.RequestUri.AbsoluteUri; return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) }); }
    }
}
