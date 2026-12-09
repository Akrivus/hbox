using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

static class ReplayRatingTests
{
    private static int checks;
    public static async Task Run()
    {
        UnityEngine.Application.persistentDataPath = Path.Combine(Path.GetFullPath("Temp/DiscordTests"), Guid.NewGuid().ToString("N"));
        FolderSource.RatingCandidates.Clear();
        var first = new ReplayStatusRecord { channelKey = "show", slug = "first", title = "First episode", synopsis = "France brings a probability receipt.",
            context = "Show", discordChannelId = "stream", discordMessageId = "announcement", upVotes = 2, eligibleNow = true };
        var second = new ReplayStatusRecord { channelKey = "show", slug = "second", title = "Second episode", context = "Show", timesReplayed = 2 };
        FolderSource.RatingCandidates.AddRange(new[] { first, second });
        var ledgerPath = Path.Combine(UnityEngine.Application.persistentDataPath, "hbox-discord-votes.json");
        var ledger = DiscordReactionVotes.Open(ledgerPath, null);
        ledger.Apply("stream", "announcement", "user", "Up", true, 2, _ => true);
        var bot = new RatingBot();
        bot.Configure(new DiscordConfigs { BoosterRoleIds = new[] { "booster" }, AdminUserIds = new[] { "admin" }, SlashCommandGuildIds = new[] { "guild" } });
        await Command(bot);
        Check(bot.Data.Value<int>("flags") == 64 && bot.Data.Value<string>("content").Contains("Replay 1/2"), "rate opens a private replay browser");
        Check(bot.Data["embeds"][0].Value<string>("description") == first.synopsis && bot.Data["embeds"][0].Value<string>("url").EndsWith("stream/announcement"), "replay card includes synopsis and original announcement link");
        Check(Button(bot, 1)["emoji"].Value<string>("name") == "✖" && first.upVotes == 2, "existing channel vote is imported without adding its weight again");
        var clear = Id(bot, 1); var down = Id(bot, 2); var next = Id(bot, 3);
        await Click(bot, clear);
        Check(first.upVotes == 0 && bot.Data.Value<string>("content").Contains("Replay 1/2"), "clearing an imported rating reverses its original weight and stays put");
        var up = Id(bot, 1);
        await Click(bot, up);
        Check(first.upVotes == 2 && bot.Type == 7 && bot.Data.Value<string>("content").Contains("Replay 2/2"), "weighted rating updates totals and advances privately");
        await Reaction(bot, "announcement", true);
        Check(first.upVotes == 2, "public reaction and rate command do not double count");
        first.discordMessageId = "later-airing";
        await Reaction(bot, "later-airing", true);
        Check(first.upVotes == 2, "later airings preserve the same person's episode rating");
        await Click(bot, Id(bot, 0));
        Check(Button(bot, 1)["emoji"].Value<string>("name") == "✖" && Button(bot, 0).Value<string>("label") == "Previous (0)", "returning shows current rating and queue counts");
        await Click(bot, down);
        Check(first.upVotes == 0 && first.downVotes == 2 && bot.Data.Value<string>("content").Contains("Replay 2/2"), "switching ratings reverses the previous choice and advances");
        var secondUp = Id(bot, 1);
        await Click(bot, secondUp, "intruder");
        Check(second.upVotes == 0 && bot.Data.Value<string>("content").Contains("belongs"), "private rating view is bound to its owner");
        await Click(bot, secondUp);
        Check(second.upVotes == 2 && bot.Data.Value<string>("content").Contains("End of the replay queue"), "unannounced replay can be rated and end does not wrap");
        await Command(bot);
        await Click(bot, next);
        // The original session controls remain valid until expiry and retain stable episode identities.
        await Click(bot, secondUp);
        Check(second.upVotes == 2, "repeated rating delivery cannot add another vote");
        Check(new DiscordReactionVotes(ledgerPath, null).GetVotes("replay:show", "second", "user").Up == 2, "ratings persist without needing a Discord message");
        FolderSource.RatingCandidates.Remove(second);
        await Click(bot, secondUp);
        Check(bot.Data.Value<string>("content").Contains("no longer available"), "deleted replay rejects stale buttons");
        FolderSource.RatingCandidates.Clear();
        await Command(bot);
        Check(bot.Data["components"].Count() == 0 && bot.Data.Value<string>("content").Contains("no available replays"), "empty replay queue is handled privately");
        FolderSource.RatingCandidates.Add(first);
        await Command(bot);
        up = Id(bot, 1);
        bot.Now = bot.Now.AddMinutes(16);
        await Click(bot, up);
        Check(bot.Data.Value<string>("content").Contains("/rate") && bot.Data.Value<string>("content").Contains("expired"), "expired rating session asks for rate command");
        var schema = JArray.FromObject(typeof(DiscordBotService).GetMethod("BuildSlashCommandsPayload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, null));
        Check(schema.Any(command => command.Value<string>("name") == "rate"), "rate slash command is registered");
        FolderSource.RatingCandidates.Clear();
        Console.WriteLine($"{checks} replay rating checks passed.");
    }

    private static JObject Payload(string user = "user") => new JObject { ["id"] = "interaction", ["token"] = "fake", ["application_id"] = "app", ["guild_id"] = "guild", ["type"] = 2,
        ["member"] = new JObject { ["user"] = new JObject { ["id"] = user }, ["roles"] = new JArray("booster") }, ["data"] = new JObject { ["name"] = "rate" } };
    private static Task Command(RatingBot bot) => Dispatch(bot, "INTERACTION_CREATE", Payload());
    private static Task Click(RatingBot bot, string id, string user = "user")
    {
        var payload = Payload(user); payload["type"] = 3; payload["data"] = new JObject { ["custom_id"] = id };
        return Dispatch(bot, "INTERACTION_CREATE", payload);
    }
    private static Task Reaction(RatingBot bot, string message, bool add) => Dispatch(bot, add ? "MESSAGE_REACTION_ADD" : "MESSAGE_REACTION_REMOVE",
        new JObject { ["channel_id"] = "stream", ["message_id"] = message, ["user_id"] = "user", ["guild_id"] = "guild", ["emoji"] = new JObject { ["name"] = "thumbsup" }, ["member"] = new JObject { ["roles"] = new JArray("booster") } });
    private static Task Dispatch(DiscordBotService bot, string type, JToken payload) => (Task)typeof(DiscordBotService)
        .GetMethod("HandleDispatchAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, new object[] { type, payload });
    private static JToken Button(RatingBot bot, int index) => bot.Data["components"][0]["components"][index];
    private static string Id(RatingBot bot, int index) => Button(bot, index).Value<string>("custom_id");
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
    private sealed class RatingBot : DiscordBotService
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        protected override DateTimeOffset VoteViewTime => Now;
        public JObject Reply;
        public int Type => Reply.Value<int>("type");
        public JObject Data => (JObject)Reply["data"];
        protected override Task SendRestRequestAsync(string url, string method, object payload = null) { Reply = JObject.FromObject(payload); return Task.CompletedTask; }
    }
}
