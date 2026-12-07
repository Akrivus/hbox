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
            var message = new YouTubeChatMessage { id = "viewer-message", videoId = "abcDEF_12-3", authorName = "Viewer", text = "@everyone please add Honduras", publishedAt = "2026-12-06T12:00:00Z" };
            var id = await DiscordBotService.SendYouTubeChatAsync(message, "1234567890", CancellationToken.None);
            Check(id == "receipt" && bot.Url == "https://discord.com/api/v10/channels/1234567890/messages", "Configured channel and confirmed receipt");
            Check(bot.Body["allowed_mentions"]["parse"].HasValues == false, "Viewer text cannot ping Discord members");
            Check(bot.Body.Value<string>("nonce") == message.Nonce && bot.Body.Value<bool>("enforce_nonce"), "Stable nonce protects ambiguous short-window retries");
            Check(bot.Body["embeds"][0].Value<string>("description") == message.text && bot.Body["embeds"][0].Value<string>("url") == message.StreamUrl, "Original message and broadcast link are preserved");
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
            Check(queued.Settings.PitchChannelId == "1234567890", "Pitch destination defaults to the existing review channel");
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
        public string Url; public JObject Body; public int Sends; public bool EmptyReceipt;
        protected override Task<JToken> SendRestJsonAsync(string url, string method, object payload, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); Sends++; Url = url; Body = JObject.FromObject(payload);
            return Task.FromResult<JToken>(EmptyReceipt ? new JObject() : new JObject { ["id"] = "receipt", ["channel_id"] = "1234567890" });
        }
    }
}
