using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

static class PrivateVoteTests
{
    private static int checks;
    public static async Task Run()
    {
        UnityEngine.Application.persistentDataPath = Path.Combine(Path.GetFullPath("Temp/DiscordTests"), Guid.NewGuid().ToString("N"));
        PitchCandidateStore.PrivatePitches.Clear();
        var first = Pitch("first"); var second = Pitch("second");
        PitchCandidateStore.PrivatePitches.AddRange(new[] { first, second });
        var bot = new VoteBot();
        bot.Configure(new DiscordConfigs { AdminUserIds = new[] { "admin" }, SlashCommandGuildIds = new[] { "guild" } });
        await Command(bot);
        Check(bot.Data.Value<int>("flags") == 64 && bot.Data["embeds"].Count() == 1, "vote command returns a private embed");
        Check(bot.Data.Value<string>("content").Contains("1/2"), "view lists currently open pitches");
        var up = VoteButton(bot, 1).Value<string>("custom_id"); var down = VoteButton(bot, 2).Value<string>("custom_id"); var next = Button(bot, "Next");
        Check(up.Length <= 100 && bot.Data["components"].Count() == 1 && bot.Data["components"][0]["components"].Count() == 4, "four controls share one Discord action row");
        Check(VoteButton(bot, 0).Value<string>("label") == "Previous (0)" && VoteButton(bot, 1).Value<int>("style") == 3 &&
            VoteButton(bot, 2).Value<int>("style") == 4 && VoteButton(bot, 3).Value<string>("label") == "Next (1)", "row order includes open-pitch counts before and after the current card");
        var ids = bot.Data["components"].SelectMany(row => row["components"]).Select(button => button.Value<string>("custom_id")).ToArray();
        Check(ids.Distinct().Count() == ids.Length, "every button has a unique custom ID even at page boundaries");
        await Click(bot, up);
        Check(first.upVotes == 3 && bot.Type == 7, "button uses admin vote weight and updates existing private message");
        Check(bot.Data.Value<string>("content").Contains("2/2") && VoteButton(bot, 0).Value<string>("label") == "Previous (1)" &&
            VoteButton(bot, 3).Value<string>("label") == "Next (0)", "approval advances even without closing the pitch and updates queue counts");
        await Click(bot, Button(bot, "Previous"));
        Check(VoteButton(bot, 1)["emoji"].Value<string>("name") == "✖" && !VoteButton(bot, 1).Value<bool>("disabled"), "selected upvote becomes a clickable cross");
        await Click(bot, up);
        Check(first.upVotes == 3, "repeated button clicks do not add votes");
        await Dispatch(bot, "MESSAGE_REACTION_ADD", JObject.Parse("{channel_id:'channel',message_id:'first',user_id:'admin',guild_id:'guild',emoji:{name:'thumbsup'}}"));
        Check(first.upVotes == 3, "channel reaction and private button share one vote");
        await Click(bot, down);
        Check(first.upVotes == 0 && first.downVotes == 3, "changing choice reverses original weighted vote once");
        Check(bot.Data.Value<string>("content").Contains("2/2"), "downvote automatically advances without requiring Next");
        await Click(bot, Button(bot, "Previous"));
        Check(VoteButton(bot, 2)["emoji"].Value<string>("name") == "✖" && VoteButton(bot, 1)["emoji"].Value<string>("name") != "✖", "switching votes moves the cross to the red button");
        await Click(bot, VoteButton(bot, 2).Value<string>("custom_id"));
        Check(first.upVotes == 0 && first.downVotes == 0, "red cross clears the downvote");
        Check(bot.Data.Value<string>("content").Contains("1/2"), "clearing a vote stays on the current pitch");
        await Click(bot, up);
        await Click(bot, Button(bot, "Previous"));
        await Click(bot, VoteButton(bot, 1).Value<string>("custom_id"));
        Check(first.upVotes == 0 && VoteButton(bot, 1)["emoji"].Value<string>("name") != "✖", "green cross clears the upvote and restores the thumb");
        await Click(bot, next);
        Check(bot.Data.Value<string>("content").Contains("2/2"), "next button browses other pitch cards");
        await Click(bot, VoteButton(bot, 2).Value<string>("custom_id"));
        Check(bot.Data.Value<string>("content").Contains("End of the open pitch queue") && bot.Data.Value<string>("content").Contains("2/2"),
            "last vote signals the end without wrapping to the start");
        await Click(bot, VoteButton(bot, 2).Value<string>("custom_id"));
        var secondUp = VoteButton(bot, 1).Value<string>("custom_id");
        await Click(bot, secondUp, "intruder");
        Check(bot.Data.Value<int>("flags") == 64 && second.upVotes == 0 && bot.Data.Value<string>("content").Contains("belongs"), "another user cannot operate a private vote session");
        second.expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        await Click(bot, secondUp);
        Check(second.upVotes == 0 && bot.Data.Value<string>("content").Contains("no longer open"), "stale buttons cannot vote after timeout");
        first.approvalScore = 3;
        await Click(bot, up);
        Check(first.status == PitchStatus.QueuedAsIdea && bot.Data["components"].Count() == 0, "approval closes the card and removes active vote controls");
        await Click(bot, up);
        Check(first.upVotes == 3, "closed pitch ignores repeated stale clicks");
        await Command(bot);
        Check(bot.Data.Value<int>("flags") == 64 && bot.Data["embeds"].Count() == 0, "empty pitch deck remains private");
        second.expiresAtUtc = null;
        await Command(bot);
        secondUp = VoteButton(bot, 1).Value<string>("custom_id");
        bot.Now = bot.Now.AddMinutes(16);
        await Click(bot, secondUp);
        Check(second.upVotes == 0 && bot.Data.Value<string>("content").Contains("expired"), "expired sessions ask users to reopen vote");
        var path = Path.Combine(UnityEngine.Application.persistentDataPath, "hbox-discord-votes.json");
        Check(new DiscordReactionVotes(path, null).GetVotes("channel", "first", "admin").Up == 3, "button vote survives ledger reload");
        var total = 0;
        var ledger = DiscordReactionVotes.Open(path, null);
        Check(ReferenceEquals(ledger, DiscordReactionVotes.Open(path, null)), "loaded bot contexts share a single ledger");
        Check(!ledger.Select("channel", "closed", "user", "Up", 1, (u, d) => false) &&
            ledger.GetVotes("channel", "closed", "user").Up == total, "rejected vote does not consume ledger entry");
        PitchCandidateStore.PrivatePitches.Clear();
        Console.WriteLine($"{checks} private pitch voting checks passed.");
    }

    private static PitchCandidate Pitch(string id) => new PitchCandidate { id = id, channelKey = "show", context = "Show", discordChannelId = "channel", discordMessageId = id, status = PitchStatus.PostedForVote };
    private static JObject Payload(string user = "admin") => new JObject { ["id"] = "interaction", ["token"] = "fake", ["application_id"] = "app", ["guild_id"] = "guild", ["type"] = 2,
        ["member"] = new JObject { ["user"] = new JObject { ["id"] = user } }, ["data"] = new JObject { ["name"] = "vote" } };
    private static Task Command(VoteBot bot) => Dispatch(bot, "INTERACTION_CREATE", Payload());
    private static Task Click(VoteBot bot, string customId, string user = "admin")
    {
        var payload = Payload(user); payload["type"] = 3; payload["data"] = new JObject { ["custom_id"] = customId };
        return Dispatch(bot, "INTERACTION_CREATE", payload);
    }
    private static Task Dispatch(DiscordBotService bot, string type, JToken payload) => (Task)typeof(DiscordBotService)
        .GetMethod("HandleDispatchAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, new object[] { type, payload });
    private static string Button(VoteBot bot, string label) => bot.Data["components"].SelectMany(row => row["components"]).First(button =>
        button.Value<string>("label") == label || button.Value<string>("label")?.StartsWith(label + " (") == true).Value<string>("custom_id");
    private static JToken VoteButton(VoteBot bot, int index) => bot.Data["components"][0]["components"][index];
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
    private sealed class VoteBot : DiscordBotService
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        protected override DateTimeOffset VoteViewTime => Now;
        public JObject Reply;
        public int Type => Reply.Value<int>("type");
        public JObject Data => (JObject)Reply["data"];
        protected override Task SendRestRequestAsync(string url, string method, object payload = null) { Reply = JObject.FromObject(payload); return Task.CompletedTask; }
    }
}
