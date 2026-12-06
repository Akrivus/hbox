using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

static class RuntimeCommandTests
{
    private static int checks;
    public static async Task Run()
    {
        var root = Path.Combine(Path.GetFullPath("Temp/DiscordTests"), Guid.NewGuid().ToString("N"));
        UnityEngine.Application.persistentDataPath = root;
        var bot = new RuntimeBot();
        bot.Configure(new DiscordConfigs { AdminUserIds = new[] { "admin" }, AdminRoleIds = new[] { "admin-role" }, BoosterRoleIds = new[] { "booster" } });
        await Command(bot, Payload("stream"));
        Check(bot.LastContent.Contains("No stream URL"), "unset stream explains admin setter");
        await Command(bot, Payload("stream", "member", "https://example.com/watch"));
        Check(bot.LastContent.Contains("Access denied"), "ordinary users cannot set URL");
        var boost = Payload("stream", "member", "https://example.com/watch");
        boost["member"]["roles"] = new JArray("booster");
        await Command(bot, boost);
        Check(bot.LastContent.Contains("Access denied"), "booster privileges do not grant admin commands");
        await Command(bot, Payload("stream", "admin", "javascript:alert(1)"));
        Check(bot.LastContent.Contains("valid HTTP"), "invalid URL rejected");
        await Command(bot, Payload("stream", "admin", "https://example.com/watch"));
        Check(bot.LastContent.Contains("saved"), "configured admin saves stream link");
        await Command(bot, Payload("stream"));
        Check(bot.LastContent.Contains("https://example.com/watch"), "any user can retrieve stream link");
        var path = Path.Combine(root, "hbox-discord-premieres.json");
        Check(new DiscordPremiereState(path).StreamUrl == "https://example.com/watch", "stream URL survives reload from disk");
        var role = Payload("stream", "role-user", "https://example.com/new");
        role["member"]["roles"] = new JArray("admin-role");
        await Command(bot, role);
        Check(bot.LastContent.Contains("saved"), "configured admin role can set URL");

        await Command(bot, Payload("refresh"));
        Check(bot.LastContent.Contains("Access denied") && bot.Reloads == 0, "non-admin refresh has no side effects");
        var start = bot.Requests.Count;
        await Command(bot, Payload("refresh", "admin"));
        Check(bot.Reloads == 1 && bot.Requests[start].Body.Value<int>("type") == 5 && bot.LastContent.Contains("Reloaded"), "admin refresh defers then reloads and reports completion");
        var nativeAdmin = Payload("refresh", "native-admin"); nativeAdmin["member"]["permissions"] = "8";
        await Command(bot, nativeAdmin);
        Check(bot.Reloads == 2, "Discord Administrator permission shares superuser authorization");
        var schema = JArray.FromObject(typeof(DiscordBotService).GetMethod("BuildSlashCommandsPayload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, null));
        Check(schema.Any(value => value.Value<string>("name") == "refresh") &&
            schema.Single(value => value.Value<string>("name") == "stream")["options"][0].Value<string>("name") == "set", "command schema exposes stream optional setter and refresh");

        typeof(DiscordBotService).GetField("enableBot", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(bot, true);
        typeof(DiscordBotService).GetField("botToken", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(bot, "fake");
        var idea = new Idea { PremiereApprovalId = "show:pitch-1", PremiereDiscordUserIds = new List<string> { "voter-1", "voter-1", "voter-2" } };
        await Task.WhenAll(bot.NotifyPremiereAsync(idea, "Premiere"), bot.NotifyPremiereAsync(idea, "Premiere"));
        Check(bot.Dms == 2 && bot.Requests.Any(request => request.Body.Value<string>("content")?.Contains("https://example.com/new") == true), "one DM per unique voter with current watch link");
        Check(!new DiscordPremiereState(path).ClaimPremiere(idea.PremiereApprovalId), "premiere delivery reservation survives process restart");
        await bot.NotifyPremiereAsync(JsonConvert.DeserializeObject<Idea>(JsonConvert.SerializeObject(idea)), "Replay");
        Check(bot.Dms == 2, "serialized episodes and replays do not repeat notifications");
        bot.FailDm = true;
        idea.PremiereApprovalId = "show:pitch-2";
        await bot.NotifyPremiereAsync(idea, "Blocked DMs");
        var attempts = bot.Dms;
        await bot.NotifyPremiereAsync(idea, "Replay");
        Check(bot.Dms == attempts, "failed or ambiguous DM deliveries do not get resent on replay");
        var corrupt = Path.Combine(root, "corrupt.json"); File.WriteAllText(corrupt, "{broken");
        try { new DiscordPremiereState(corrupt); Check(false, "corrupt state must fail closed"); }
        catch (JsonException) { checks++; }
        ConfigReload(root);
        var ledgerPath = Path.Combine(root, "votes.json");
        var ledger = new DiscordReactionVotes(ledgerPath, _ => { });
        ledger.Apply("channel", "pitch", "admin-voter", "Up", true, 3, _ => true);
        ledger.Apply("channel", "pitch", "removed", "Up", true, 1, _ => true);
        ledger.Apply("channel", "pitch", "removed", "Up", false, 1, _ => true);
        Check(new DiscordReactionVotes(ledgerPath, _ => { }).GetUpvoters("channel", "pitch").SequenceEqual(new[] { "admin-voter" }),
            "existing reaction ledger recovers active voter IDs across restart without multiplying weighted votes");
        Console.WriteLine($"{checks} Discord runtime command and premiere checks passed.");
    }

    private static void ConfigReload(string root)
    {
        var path = Path.Combine(root, "configs.json");
        var manager = new ConfigManager { SharedConfigPath = "missing-shared.json", ConfigPath = path };
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", _ => { });
        File.WriteAllText(path, "[{Type:'discord',AdminDailyIdeaLimit:31}]"); manager.LoadConfigs();
        File.WriteAllText(path, "[{Type:'discord',AdminDailyIdeaLimit:42}]"); manager.LoadConfigs();
        var values = new List<int>();
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", value => values.Add(((DiscordConfigs)value).AdminDailyIdeaLimit));
        Check(values.SequenceEqual(new[] { 42 }), "reloaded config cache contains only latest settings");
        typeof(ConfigManager).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(manager, null);
        Check(ConfigManager.ReloadAll() == 1, "refresh reaches registered live config managers");
        typeof(ConfigManager).GetMethod("OnDestroy", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(manager, null);
    }

    private static JObject Payload(string command, string user = "member", string url = null) => new JObject
    {
        ["id"] = "interaction", ["token"] = "test", ["application_id"] = "app", ["guild_id"] = "guild",
        ["member"] = new JObject { ["user"] = new JObject { ["id"] = user } },
        ["data"] = new JObject { ["name"] = command, ["options"] = url == null ? new JArray() : new JArray(new JObject { ["name"] = "set", ["value"] = url }) }
    };
    private static Task Command(DiscordBotService bot, JObject payload) => (Task)typeof(DiscordBotService)
        .GetMethod("HandleApplicationCommandAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, new object[] { payload });
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }

    private sealed class RuntimeBot : DiscordBotService
    {
        public readonly List<(string Url, JObject Body)> Requests = new List<(string, JObject)>();
        public int Reloads, Dms;
        public bool FailDm;
        public string LastContent => Requests.Last().Body["data"]?.Value<string>("content") ?? Requests.Last().Body.Value<string>("content") ?? "";
        protected override Task<int> ReloadRuntimeConfigsAsync() { Reloads++; return Task.FromResult(3); }
        protected override Task<JToken> SendRestJsonAsync(string url, string method, object payload = null)
        {
            Requests.Add((url, payload == null ? new JObject() : JObject.FromObject(payload)));
            if (url.EndsWith("/channels/dm/messages"))
            {
                Dms++;
                if (FailDm) throw new IOException("DMs blocked");
            }
            return Task.FromResult<JToken>(new JObject { ["id"] = "dm" });
        }
    }
}
