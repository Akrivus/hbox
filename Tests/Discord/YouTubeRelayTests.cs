using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

static class YouTubeRelayTests
{
    public static async Task Run()
    {
        var checks = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception(label); checks++; }
        UnityEngine.Application.persistentDataPath = Path.GetFullPath("Temp/DiscordTests/youtube-" + Guid.NewGuid().ToString("N"));
        var bot = new RelayBot();
        bot.Configure(new DiscordConfigs { EnableBot = true, BotToken = "fake-test-token" });
        try
        {
            var message = new YouTubeChatMessage { id = "viewer-message", videoId = "abcDEF_12-3", authorName = "Viewer", authorProfileImageUrl = "https://yt3.ggpht.com/viewer-photo", text = "@everyone please add Honduras", publishedAt = "2026-12-06T12:00:00Z" };
            var id = await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            var originalName = message.authorName;
            message.authorName = "  @Viewer@home  ";
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(bot.Body.Value<string>("username") == "Viewer@home" && message.authorName == "  @Viewer@home  ",
                "Webhook strips the leading YouTube handle marker, preserves internal @ signs and never rewrites archived names");
            message.authorName = "@";
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(bot.Body.Value<string>("username") == "YouTube viewer", "Bare handle marker gets a usable fallback");
            message.authorName = originalName;
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(id == "receipt" && bot.Url == "https://discord.com/api/v10/webhooks/5555555555/fake-webhook-token?wait=true", "Webhook send waits for a confirmed receipt");
            Check(bot.Body["allowed_mentions"]["parse"].HasValues == false, "Viewer text cannot ping Discord members");
            Check(bot.Body.Value<string>("username") == "Viewer" && bot.Body.Value<string>("avatar_url") == message.authorProfileImageUrl, "Viewer username and profile picture override webhook defaults");
            Check(bot.Body.Value<string>("content") == message.text && bot.Body["embeds"] == null && bot.Body.Value<int>("flags") == 4, "Chat is posted as plain body text without explicit or automatic embeds");
            Check(bot.HookLists == 1 && bot.HookCreates == 1, "Missing dedicated webhook is discovered and created once");
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(bot.HookLists == 1 && bot.HookCreates == 1, "Later messages reuse the dedicated webhook");
            var explicitUrl = "https://discord.com/api/webhooks/7777777777/explicit-token";
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", explicitUrl, CancellationToken.None);
            Check(bot.HookLists == 1 && bot.HookCreates == 1 && bot.Url.Contains("7777777777/explicit-token?wait=true"), "Explicit webhook is verified and used without Manage Webhooks discovery");
            bot.WrongWebhookChannel = true;
            try { await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", "https://discord.com/api/webhooks/8888888888/other-token", CancellationToken.None); throw new Exception("Expected channel mismatch"); }
            catch (InvalidDataException) { checks++; }
            bot.WrongWebhookChannel = false;
            var originalText = message.text; message.text = new string('x', 1998) + "🌍" + "tail"; message.authorName = new string('a', 79) + "🌍tail";
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(bot.Body.Value<string>("content").Length <= 2000 && bot.Body.Value<string>("username").Length <= 80 && !char.IsHighSurrogate(bot.Body.Value<string>("content")[1998]), "Discord length limits do not split surrogate pairs");
            Check(message.text.Length > 2000, "Relay presentation never truncates the archived source object");
            message.text = originalText; message.authorName = "Discord fan"; message.authorProfileImageUrl = null;
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(bot.Body.Value<string>("username") == "YouTube viewer" && bot.Body["avatar_url"] == null, "Invalid webhook names and older messages without avatars have usable defaults");
            message.authorName = "Viewer";
            typeof(DiscordBotService).GetMethod("OnDestroy", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, null);
            bot = new RelayBot { ExistingHook = true }; bot.Configure(new DiscordConfigs { EnableBot = true, BotToken = "fake-test-token" });
            await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(bot.HookLists == 1 && bot.HookCreates == 0, "A new runtime reuses the existing named incoming webhook instead of creating another");
            var cancellation = new CancellationTokenSource(); cancellation.Cancel(); var sent = bot.Sends;
            try { await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", cancellation.Token); throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { Check(bot.Sends == sent, "Cancellation prevents a new Discord post"); }
            bot.EmptyReceipt = true;
            try { await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None); throw new Exception("Expected missing receipt failure"); }
            catch (InvalidDataException) { checks++; }
            bot.Configure(new DiscordConfigs { EnableBot = false });
            try { await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None); throw new Exception("Expected disabled bot failure"); }
            catch (InvalidOperationException) { checks++; }
            bot.Configure(new DiscordConfigs { EnableBot = true, BotToken = "fake-test-token" }); bot.EmptyReceipt = false;
            var config = new YouTubeConfigs { ChatDiscordChannelId = "1234567890", ChatPitchGeneratorSlug = "polbots-default", ChatPitchMinimumVotesToQueue = 2, ChatPitchApprovalScore = 2 };
            var source = new WebSourceDocument { provider = "youtube", id = "cluster:test", selftext = "A conversation" };
            Check(await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None), "Cluster bridge uses shared submission queue");
            var queued = ServerSource.Submissions[ServerSource.Submissions.Count - 1];
            Check(ServerSource.LastReviewGenerator == "polbots-default" && queued.Settings.PromptRoot == "YouTube Chat" && queued.Settings.PitchMinimumVotesToQueue == 2 && queued.Settings.PitchApprovalScore == 2, "Cluster target, prompt root and voting policy reach normal intake");
            Check(queued.Settings.PitchChannelId == null && queued.Publish == null,
                "YouTube pitches default to generator's normal context-aware webhook publisher, never the raw relay channel");
            config.ChatPitchDiscordChannelId = " 9876543210 ";
            Check(await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None), "Explicit numeric pitch destination still queues review");
            queued = ServerSource.Submissions[ServerSource.Submissions.Count - 1];
            Check(queued.Settings.PitchChannelId == "9876543210" && queued.Publish != null, "Explicit channel override selects bot publisher for the requested destination");
            config.ChatPitchDiscordChannelId = " ";
            Check(await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None) && ServerSource.Submissions[ServerSource.Submissions.Count - 1].Publish == null,
                "Blank override restores generator webhook routing");
            config.ChatPitchDiscordChannelId = null;
            config.ChatPitchGeneratorSlug = "default";
            ServerSource.CurrentContextKey = "polbots";
            Check(await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None), "Short default alias resolves in the active scene");
            queued = ServerSource.Submissions[ServerSource.Submissions.Count - 1];
            ServerSource.CurrentContextKey = "pbnn";
            Check(queued.Settings.GeneratorSlug == "polbots-default" && queued.Current(), "Changing scenes after enqueue retains the original concrete target");
            Check(await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None) && ServerSource.LastReviewGenerator == "pbnn-default", "The next default submission follows the newly active scene");
            config.ChatPitchGeneratorSlug = "polbots-default";
            Check(await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None) && ServerSource.LastReviewGenerator == "polbots-default", "A full slug still targets a different loaded show explicitly");
            config.ChatPitchGeneratorSlug = "default"; ServerSource.CurrentContextKey = "unavailable";
            var before = ServerSource.Submissions.Count;
            Check(!await DiscordBotService.SubmitYouTubeClusterAsync(source, config, CancellationToken.None) && ServerSource.Submissions.Count == before, "Missing active-scene default does not fall back to another show");
            ServerSource.CurrentContextKey = "polbots";
        }
        finally { typeof(DiscordBotService).GetMethod("OnDestroy", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, null); }
        Console.WriteLine($"{checks} YouTube Discord relay checks passed.");
    }
    private sealed class RelayBot : DiscordBotService
    {
        public string Url; public JObject Body; public int Sends; public bool EmptyReceipt, WrongWebhookChannel, ExistingHook;
        public int HookLists, HookCreates;
        protected override Task<JToken> SendRestJsonAsync(string url, string method, object payload, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); Sends++; Url = url; Body = payload == null ? null : JObject.FromObject(payload);
            if (url.EndsWith("/webhooks") && method == "GET")
            {
                HookLists++;
                return Task.FromResult<JToken>(ExistingHook ? new JArray(new JObject { ["type"] = 1, ["name"] = "HBOx YouTube chat", ["id"] = "5555555555", ["token"] = "fake-webhook-token", ["channel_id"] = "1234567890" }) : new JArray());
            }
            if (url.EndsWith("/webhooks") && method == "POST") { HookCreates++; return Task.FromResult<JToken>(new JObject { ["id"] = "5555555555", ["token"] = "fake-webhook-token", ["channel_id"] = "1234567890" }); }
            if (method == "GET" && url.Contains("/webhooks/")) return Task.FromResult<JToken>(new JObject { ["channel_id"] = WrongWebhookChannel ? "different" : "1234567890" });
            return Task.FromResult<JToken>(EmptyReceipt ? new JObject() : new JObject { ["id"] = "receipt", ["channel_id"] = "1234567890" });
        }
    }
}
