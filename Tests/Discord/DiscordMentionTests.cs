using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

static class DiscordMentionTests
{
    private const string BotId = "1111111111";
    private static JObject Message() => new JObject
    {
        ["id"] = "2222222222", ["guild_id"] = "3333333333", ["channel_id"] = "4444444444", ["type"] = 0,
        ["timestamp"] = DateTimeOffset.UtcNow.AddSeconds(-20).ToString("O"), ["content"] = "<@1111111111> France is getting cooked",
        ["mentions"] = new JArray(new JObject { ["id"] = BotId }),
        ["author"] = new JObject { ["id"] = "5555555555", ["username"] = "viewer", ["global_name"] = "A viewer", ["bot"] = false },
        ["member"] = new JObject { ["nick"] = "Our regular" }
    };
    public static async Task Run()
    {
        int checks = 0; void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
        var options = new DiscordLiveReactionConfigs { Enabled = true, ChannelIds = new[] { "4444444444" } };
        var parsed = DiscordMentionTrigger.Parse(Message(), BotId, options, DateTimeOffset.UtcNow);
        Check(parsed != null && parsed.source == "discord" && parsed.text == "France is getting cooked" && parsed.authorName == "Our regular", "Mention strips bot token and preserves source identity/display name");
        foreach (var mutate in new Action<JObject>[] {
            m => m["author"]["bot"] = true, m => m["author"]["id"] = BotId, m => m["webhook_id"] = "9999999999",
            m => m.Remove("guild_id"), m => m["channel_id"] = "9999999999", m => m["content"] = "No mention",
            m => m["content"] = "<@11111111110> wrong bot", m => m["content"] = "<@1111111111>",
            m => m["mentions"] = new JArray(), m => m["type"] = 7,
            m => m["timestamp"] = DateTimeOffset.UtcNow.AddHours(-1).ToString("O"),
            m => m["timestamp"] = "invalid", m => m["timestamp"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O") })
        {
            var row = Message(); mutate(row); Check(DiscordMentionTrigger.Parse(row, BotId, options, DateTimeOffset.UtcNow) == null,
                "Reject bot/webhook loops, self, DMs, unlisted channel, non-mention, wrong bot, empty, system and stale events");
        }
        var reply = Message(); reply["type"] = 19; reply["content"] = "<@!1111111111> hello <@6666666666> <@&7777777777> <#8888888888>";
        Check(DiscordMentionTrigger.Parse(reply, BotId, options, DateTimeOffset.UtcNow).text == "hello [user mention] [role mention] [channel mention]", "Explicit mention replies accepted and other ID tokens normalized");
        options.Enabled = false;
        Check(DiscordMentionTrigger.Parse(Message(), BotId, options, DateTimeOffset.UtcNow) == null, "Disabled trigger ignores mentions"); options.Enabled = true;
        try { new DiscordLiveReactionConfigs { Enabled = true }.ValidateDiscord(); throw new Exception("Expected allowlist validation"); }
        catch (ArgumentException) { checks++; }
        UnityEngine.Application.persistentDataPath = Path.GetFullPath("Temp/DiscordTests/mentions-" + Guid.NewGuid().ToString("N"));
        var bot = new MentionBot();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DiscordBotService);
        try
        {
            bot.Configure(new DiscordConfigs { EnableBot = true, BotToken = "test-token", LiveReactions = options });
            type.GetField("selfUserId", flags).SetValue(bot, BotId);
            var intents = (int)type.GetProperty("GatewayIntents", flags).GetValue(bot);
            Check((intents & (1 << 9)) != 0 && (intents & (1 << 15)) == 0, "Mention-only gateway enables guild messages without privileged content intent");
            bot.Configure(new DiscordConfigs { EnableBot = true, BotToken = "test-token", LiveReactions = options,
                SubmissionChannels = new System.Collections.Generic.Dictionary<string, DiscordSubmissionChannelConfigs> {
                    ["4444444444"] = new DiscordSubmissionChannelConfigs { GeneratorSlug = "show-default" } } });
            var pitchesBefore = ServerSource.Submissions.Count;
            DiscordLiveReactionRuntime.Captured.Clear();
            await (Task)type.GetMethod("HandleDispatchAsync", flags).Invoke(bot, new object[] { "MESSAGE_CREATE", Message() });
            Check(DiscordLiveReactionRuntime.Captured.Count == 0, "Gateway callback queues without touching Unity or storage");
            Check(ServerSource.Submissions.Count == pitchesBefore, "A live mention does not also enter the channel's generic submission pitch pipeline");
            type.GetMethod("TickLiveReactions", flags).Invoke(bot, null);
            Check(DiscordLiveReactionRuntime.Captured.Count == 1 && DiscordLiveReactionRuntime.Captured[0].contextKey == "polbots", "Main thread binds mention to active show and hands it to shared runtime");
            Check(bot.Eyes == 1, "Saved mention receives an eyes reaction on the original message");
            await (Task)type.GetMethod("HandleDispatchAsync", flags).Invoke(bot, new object[] { "MESSAGE_CREATE", Message() });
            type.GetField("nextLiveReactionTick", flags).SetValue(bot, DateTime.MinValue);
            type.GetMethod("TickLiveReactions", flags).Invoke(bot, null);
            Check(bot.Eyes == 1, "Duplicate gateway messages do not repeat acknowledgment");
            var failing = Message(); failing["id"] = "2222222223"; failing["content"] = "<@1111111111> !topic France debates Britain";
            bot.FailReaction = true;
            await (Task)type.GetMethod("HandleDispatchAsync", flags).Invoke(bot, new object[] { "MESSAGE_CREATE", failing });
            type.GetField("nextLiveReactionTick", flags).SetValue(bot, DateTime.MinValue);
            type.GetMethod("TickLiveReactions", flags).Invoke(bot, null);
            Check(DiscordLiveReactionRuntime.Captured.Count == 2 && !(bool)type.GetField("liveReactionStorageFailed", flags).GetValue(bot),
                "Missing reaction permission does not lose the saved topic or stop intake");
            var scene = DiscordMentionTrigger.Parse(Message(), BotId, options, DateTimeOffset.UtcNow);
            scene.text = "!scene France debates Britain"; scene.contextKey = "polbots";
            Check(await (Task<bool>)type.GetMethod("SubmitDiscordSceneAsync", flags).Invoke(bot, new object[] { scene, CancellationToken.None }),
                "Explicit Discord scene request enters the shared pitch submission process");
            var submission = ServerSource.Submissions[ServerSource.Submissions.Count - 1];
            Check(submission.Source.provider == "discord" && submission.Settings.GeneratorSlug == "polbots-default" && submission.Publish == null,
                "Discord scene requests retain provenance and use the active generator's usual webhook publisher");
            var oldToken = ((CancellationTokenSource)type.GetField("liveReactionLifetime", flags).GetValue(bot)).Token;
            bot.Configure(new DiscordConfigs { EnableBot = true, BotToken = "test-token" });
            Check(oldToken.IsCancellationRequested && ((int)type.GetProperty("GatewayIntents", flags).GetValue(bot) & (1 << 9)) == 0,
                "Disabling or refreshing cancels pending reactions and removes mention gateway subscription");
            await (Task)type.GetMethod("HandleDispatchAsync", flags).Invoke(bot, new object[] { "MESSAGE_CREATE", Message() });
            type.GetField("nextLiveReactionTick", flags).SetValue(bot, DateTime.MinValue);
            type.GetMethod("TickLiveReactions", flags).Invoke(bot, null);
            Check(DiscordLiveReactionRuntime.Captured.Count == 2 && bot.Eyes == 2, "Disabled config does not capture or react");
        }
        finally { type.GetMethod("OnDestroy", flags).Invoke(bot, null); }
        Console.WriteLine($"{checks} Discord mention trigger and gateway checks passed.");
    }
    private sealed class MentionBot : DiscordBotService
    {
        public int Eyes;
        public bool FailReaction;
        protected override Task<JToken> SendRestJsonAsync(string url, string method, object payload = null)
        {
            if (!url.Contains("/reactions/" + Uri.EscapeDataString("👀") + "/@me") || method != "PUT") throw new Exception("Unexpected REST write");
            Eyes++;
            if (FailReaction) throw new IOException("Missing reaction permission");
            return Task.FromResult<JToken>(new JObject());
        }
    }
}
