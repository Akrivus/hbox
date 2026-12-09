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

        await Command(bot, Payload("invite"));
        Check(bot.LastContent.Contains("No Discord invite"), "Unset invite explains admin setter");
        await Command(bot, Payload("invite", "member", "https://discord.gg/9yWdyk6ppE"));
        Check(bot.LastContent.Contains("Access denied"), "Only admins can save an invite");
        await Command(bot, Payload("invite", "admin", "https://discord.com/invite/9yWdyk6ppE"));
        Check(bot.LastContent.Contains("saved") && bot.LastContent.Contains("https://discord.gg/9yWdyk6ppE"), "Admin invite setter normalizes common Discord invite formats");
        Check(new DiscordPremiereState(path).InviteUrl == "https://discord.gg/9yWdyk6ppE" && new DiscordPremiereState(path).StreamUrl == "https://example.com/new",
            "Invite survives restart without changing the stream URL or premiere state");
        InviteOverlay(root);
        foreach (var invalidInvite in new[] { "https://discord.gg.evil.example/code", "http://discord.gg/code", "https://discord.com/channels/123/456", "https://discord.gg/code?next=evil", "https://discord.gg/a\nmessage" })
        {
            await Command(bot, Payload("invite", "admin", invalidInvite));
            Check(bot.LastContent.Contains("Provide a Discord invite") && new DiscordPremiereState(path).InviteUrl == "https://discord.gg/9yWdyk6ppE", "Invalid invite preserves the saved link");
        }
        await Command(bot, Payload("invite"));
        Check(bot.LastContent.Contains("Join Discord") && bot.LastContent.Contains("9yWdyk6ppE"), "Anyone can retrieve the invite privately");
        var clearInvite = Payload("invite"); clearInvite["data"]["options"] = new JArray(new JObject { ["name"] = "clear", ["value"] = true });
        await Command(bot, clearInvite);
        Check(bot.LastContent.Contains("Access denied"), "Non-admin cannot clear invite");
        clearInvite["member"]["user"]["id"] = "admin";
        await Command(bot, clearInvite);
        Check(bot.LastContent.Contains("cleared") && new DiscordPremiereState(path).InviteUrl == null, "Admin can remove invite from future replies");

        await Command(bot, Payload("refresh"));
        Check(bot.LastContent.Contains("Access denied") && bot.Reloads == 0, "non-admin refresh has no side effects");
        var start = bot.Requests.Count;
        await Command(bot, Payload("refresh", "admin"));
        Check(bot.Reloads == 1 && bot.Requests[start].Body.Value<int>("type") == 5 && bot.LastContent.Contains("Reloaded"), "admin refresh defers then reloads and reports completion");
        var nativeAdmin = Payload("refresh", "native-admin"); nativeAdmin["member"]["permissions"] = "8";
        await Command(bot, nativeAdmin);
        Check(bot.Reloads == 2, "Discord Administrator permission shares superuser authorization");
        bot.PartialReload = true;
        await Command(bot, Payload("refresh", "admin"));
        Check(bot.LastContent.Contains("unaffected settings and collectors were refreshed") && bot.LastContent.Contains("failing-config.json"),
            "Admin refresh identifies partial handler failures while confirming unaffected collectors were refreshed");
        bot.PartialReload = false;
        var schema = JArray.FromObject(typeof(DiscordBotService).GetMethod("BuildSlashCommandsPayload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bot, null));
        Check(schema.Any(value => value.Value<string>("name") == "refresh") &&
            schema.Single(value => value.Value<string>("name") == "stream")["options"][0].Value<string>("name") == "set", "command schema exposes stream optional setter and refresh");
        Check(schema.Single(value => value.Value<string>("name") == "invite")["options"].Count() == 2, "Invite command exposes optional setter and clear switch");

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
        ConfigReloadIsolation(root);
        ConfigReloadLifecycle(root);
        DiscordConfigScope(root);
        var ledgerPath = Path.Combine(root, "votes.json");
        var ledger = new DiscordReactionVotes(ledgerPath, _ => { });
        ledger.Apply("channel", "pitch", "admin-voter", "Up", true, 3, _ => true);
        ledger.Apply("channel", "pitch", "removed", "Up", true, 1, _ => true);
        ledger.Apply("channel", "pitch", "removed", "Up", false, 1, _ => true);
        Check(new DiscordReactionVotes(ledgerPath, _ => { }).GetUpvoters("channel", "pitch").SequenceEqual(new[] { "admin-voter" }),
            "existing reaction ledger recovers active voter IDs across restart without multiplying weighted votes");
        Console.WriteLine($"{checks} Discord runtime command and premiere checks passed.");
    }

    private static void InviteOverlay(string root)
    {
        var previousRoot = UnityEngine.Application.persistentDataPath;
        UnityEngine.Application.persistentDataPath = Path.Combine(root, "overlay");
        try
        {
            var label = new TMPro.TMP_Text { text = "discord.gg/original" };
            var overlay = new DiscordInviteLabel { Label = label };
            void Refresh(DiscordInviteLabel view) => typeof(DiscordInviteLabel).GetMethod("OnEnable", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(view, null);
            Refresh(overlay);
            Check(label.text == "discord.gg/original", "Unconfigured invite preserves the existing corner link");
            var statePath = Path.Combine(UnityEngine.Application.persistentDataPath, "hbox-discord-premieres.json");
            var state = DiscordPremiereState.Open(statePath);
            state.SetInviteUrl("https://discord.com/invite/updated-link"); Refresh(overlay);
            Check(label.text == "discord.gg/updated-link", "Overlay reads the command's shared saved invite without the https prefix");
            var second = new DiscordInviteLabel { Label = new TMPro.TMP_Text { text = "discord.gg/original" } };
            Refresh(second);
            Check(second.Label.text == label.text, "A newly loaded layout immediately uses the current invite");
            state.SetInviteUrl(null); Refresh(overlay); Refresh(second);
            Check(label.text == "" && second.Label.text == "" && new DiscordPremiereState(statePath).HasInviteOverride,
                "Clearing the invite blanks every overlay and survives restart rather than restoring a stale link");
            var legacyPath = Path.Combine(root, "legacy-invite.json");
            File.WriteAllText(legacyPath, "{InviteUrl:'https://discord.gg/legacy'}");
            Check(new DiscordPremiereState(legacyPath).HasInviteOverride, "Invites saved before the overlay feature remain authoritative");
        }
        finally { UnityEngine.Application.persistentDataPath = previousRoot; }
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
    private static void ConfigReloadIsolation(string root)
    {
        var firstPath = Path.Combine(root, "failing-config.json"); var secondPath = Path.Combine(root, "working-config.json");
        File.WriteAllText(firstPath, "[{Type:'discord',AdminDailyIdeaLimit:41}]");
        File.WriteAllText(secondPath, "[{Type:'discord',AdminDailyIdeaLimit:42}]");
        var first = new ConfigManager { SharedConfigPath = "missing.json", ConfigPath = firstPath };
        var second = new ConfigManager { SharedConfigPath = "missing.json", ConfigPath = secondPath };
        var applied = new List<int>(); var notifications = 0;
        first.RegisterConfig(typeof(DiscordConfigs), "discord", _ => throw new ArgumentNullException("obj", "DO_NOT_LEAK_CONFIG_SECRET"));
        first.RegisterConfig(typeof(DiscordConfigs), "discord", value => applied.Add(((DiscordConfigs)value).AdminDailyIdeaLimit));
        second.RegisterConfig(typeof(DiscordConfigs), "discord", value => applied.Add(((DiscordConfigs)value).AdminDailyIdeaLimit));
        Action badListener = () => throw new Exception("DO_NOT_LEAK_LISTENER_SECRET");
        Action goodListener = () => notifications++;
        ConfigManager.Reloaded += badListener; ConfigManager.Reloaded += goodListener;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(ConfigManager).GetMethod("Awake", flags).Invoke(first, null);
        typeof(ConfigManager).GetMethod("Awake", flags).Invoke(second, null);
        try
        {
            try { ConfigManager.ReloadAll(); throw new Exception("Expected partial refresh failure"); }
            catch (ConfigManager.ConfigRefreshException error)
            {
                Check(applied.Contains(41) && applied.Contains(42) && notifications == 1,
                    "Failing handler does not block later handlers, other contexts or machine-wide reload listeners");
                Check(error.Failures.Count == 2 && error.Message.Contains("failing-config.json") && error.Message.Contains("ArgumentNullException") &&
                    !error.Message.Contains("DO_NOT_LEAK"), "Partial refresh reports the failing file/handler and error type without raw exception secrets");
                Check(!UnityEngine.Debug.Warnings.Any(line => line.Contains("DO_NOT_LEAK")), "Refresh logs exclude raw exception credential values");
            }
        }
        finally
        {
            ConfigManager.Reloaded -= badListener; ConfigManager.Reloaded -= goodListener;
            typeof(ConfigManager).GetMethod("OnDestroy", flags).Invoke(first, null);
            typeof(ConfigManager).GetMethod("OnDestroy", flags).Invoke(second, null);
        }
    }
    private static void ConfigReloadLifecycle(string root)
    {
        var path = Path.Combine(root, "lifecycle-config.json"); File.WriteAllText(path, "[{Type:'discord'}]");
        var manager = new ConfigManager { ConfigPath = path, SharedConfigPath = "missing.json" };
        var dead = new ConfigConsumer(); var closureOwner = new ConfigConsumer(); var healthy = new ConfigConsumer();
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", dead.Apply);
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", value => closureOwner.Apply(value), closureOwner);
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", healthy.Apply);
        dead.Destroyed = closureOwner.Destroyed = true;
        manager.LoadConfigs();
        Check(dead.Calls == 0 && closureOwner.Calls == 0 && healthy.Calls == 1,
            "Refresh prunes destroyed Unity targets and explicitly owned closures before native component calls");
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", dead.Apply);
        Check(dead.Calls == 0, "Cached config is not replayed to an already destroyed component");
        var removed = new ConfigConsumer(); manager.RegisterConfig(typeof(DiscordConfigs), "discord", removed.Apply);
        var before = removed.Calls; manager.UnregisterConfig("discord", removed.Apply); manager.LoadConfigs();
        Check(removed.Calls == before, "Scene teardown unregisters its configuration handler");
        var victim = new ConfigConsumer();
        var armed = false;
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", _ => { if (armed) victim.Destroyed = true; });
        manager.RegisterConfig(typeof(DiscordConfigs), "discord", victim.Apply);
        victim.Calls = 0; armed = true;
        manager.LoadConfigs(); Check(victim.Calls == 0, "A target destroyed by an earlier handler cannot be invoked from a stale callback snapshot");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(ConfigManager).GetMethod("Awake", flags).Invoke(manager, null);
        ConfigManager.Reloaded += dead.Reload;
        try
        {
            Check(ConfigManager.ReloadAll() == 1 && dead.Calls == 0, "Destroyed machine-wide listener is removed without breaking refresh");
            manager.Destroyed = true;
            Check(ConfigManager.ReloadAll() == 0, "Destroyed config manager awaiting cleanup cannot participate in refresh");
        }
        finally { ConfigManager.Reloaded -= dead.Reload; typeof(ConfigManager).GetMethod("OnDestroy", flags).Invoke(manager, null); }
    }
    private static void DiscordConfigScope(string root)
    {
        var path = Path.Combine(root, "scope-config.json"); File.WriteAllText(path, "[{Type:'discord',EnableIdeaCommand:false}]");
        var parent = new ChatManagerContext { ConfigManager = new ConfigManager { ConfigPath = path, SharedConfigPath = "missing.json" } };
        var previous = ChatManagerContext.Current; ChatManagerContext.Current = new ChatManagerContext();
        var bot = new RuntimeBot { Parent = parent };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            typeof(DiscordBotService).GetMethod("Start", flags).Invoke(bot, null);
            parent.ConfigManager.LoadConfigs();
            Check(!(bool)typeof(DiscordBotService).GetField("enableIdeaCommand", flags).GetValue(bot), "Discord bot configuration binds to its own parent show, independent of the active show");
            typeof(DiscordBotService).GetMethod("OnDestroy", flags).Invoke(bot, null);
            File.WriteAllText(path, "[{Type:'discord',EnableIdeaCommand:true}]"); parent.ConfigManager.LoadConfigs();
            Check(!(bool)typeof(DiscordBotService).GetField("enableIdeaCommand", flags).GetValue(bot), "Destroyed Discord bot cannot be reconfigured by its former show");
        }
        finally { ChatManagerContext.Current = previous; }
    }
    private sealed class ConfigConsumer : UnityEngine.MonoBehaviour
    {
        public int Calls;
        public void Apply(object config) { if (Destroyed) throw new ArgumentNullException("obj"); Calls++; }
        public void Reload() => Apply(null);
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
        public bool FailDm, PartialReload;
        public string LastContent => Requests.Last().Body["data"]?.Value<string>("content") ?? Requests.Last().Body.Value<string>("content") ?? "";
        protected override Task<int> ReloadRuntimeConfigsAsync()
        {
            Reloads++;
            if (PartialReload) throw new ConfigManager.ConfigRefreshException(new List<string> { "failing-config.json, handler Example.Configure: ArgumentNullException" });
            return Task.FromResult(3);
        }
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
