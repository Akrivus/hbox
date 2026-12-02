using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

static class RecapTests
{
    private static int checks;
    public static Task Main() => Run();
    public static async Task Run()
    {
        var now = DateTimeOffset.UtcNow;
        var root = Path.Combine(Path.GetFullPath("Temp/DiscordTests"), Guid.NewGuid().ToString("N"));
        UnityEngine.Application.persistentDataPath = root;
        var store = new DiscordRecapService(Path.Combine(root, "discord-recaps"));
        Check(DiscordRecapService.ResolveSince(null, now, null) == now.AddHours(-24), "first request covers 24h");
        Check(DiscordRecapService.ResolveSince("6h", now, null) == now.AddHours(-6), "relative hours");
        Check(DiscordRecapService.ResolveSince("2d", now, null) == now.AddDays(-2), "relative days");
        Check(DiscordRecapService.ResolveSince("2026-01-01T09:00:00-07:00", now, null).Hour == 9, "explicit offset preserved");
        foreach (var invalid in new[] { "yesterday", "2026-01-01", "0h", "2099-01-01T00:00:00Z" })
        {
            try { DiscordRecapService.ResolveSince(invalid, now, null); throw new Exception("Accepted bad since"); }
            catch (ArgumentException) { checks++; }
        }
        store.Save("1-2-3", now.AddHours(-2), "earlier thread");
        Check(new DiscordRecapService(Path.Combine(root, "discord-recaps")).Load("1-2-3").Bulletin == "earlier thread", "checkpoint survives restart");
        Check(DiscordRecapService.ResolveSince(null, now, store.Load("1-2-3")) == now.AddHours(-2), "default resumes checkpoint");
        Check(store.Load("1-2-4") == null, "checkpoints are per user");

        var source = new JArray(Report(now.AddHours(-1), "new", "<:US:123> USA"), Report(now.AddHours(-3), "older", "🇫🇷 France"),
            new JObject { ["timestamp"] = now.AddMinutes(-1).ToString("O"), ["content"] = "ordinary chat" });
        var reports = await DiscordRecapService.ReadReportsAsync("2", now.AddHours(-4), now, _ => Task.FromResult<JToken>(source));
        Check(reports.Contains("<:US:123>") && reports.IndexOf("older") < reports.IndexOf("new"), "emojis preserved and reports chronological");
        Check(!reports.Contains("ordinary chat"), "ordinary messages ignored");
        var page1 = new JArray(Enumerable.Range(0, 100).Select(i => Report(now.AddMinutes(-1), "page one", "Actor", (1000 - i).ToString())));
        var page2 = new JArray(Report(now.AddHours(-3), "page two", "Actor", "1"));
        var calls = 0;
        reports = await DiscordRecapService.ReadReportsAsync("2", now.AddHours(-2), now, url =>
        {
            if (calls++ == 0) return Task.FromResult<JToken>(page1);
            Check(url.EndsWith("before=901"), "pagination uses oldest ID");
            return Task.FromResult<JToken>(page2);
        });
        Check(calls == 2 && !reports.Contains("page two"), "stops at time boundary");
        try
        {
            await DiscordRecapService.ReadReportsAsync("2", now.AddHours(-2), now,
                _ => Task.FromResult<JToken>(new JArray(Report(now.AddHours(-1), new string('x', 60001), "Actor"))));
            throw new Exception("Accepted oversized input");
        }
        catch (InvalidOperationException) { checks++; }
        Check(DiscordRecapService.FormatBulletin(new string('x', 5000), now.AddHours(-1), now).Length <= 1850, "Discord output bound");

        var bot = Bot();
        bot.History = source;
        var otherChannel = Payload(); otherChannel["channel_id"] = "9";
        await Command(bot, otherChannel);
        Check(bot.Requests[0].Body.Value<int>("type") == 5 && bot.Requests[0].Body["data"].Value<int>("flags") == 64, "private defer before retrieval");
        var delivered = bot.Requests.Last();
        Check(delivered.Method == "PATCH" && delivered.Url.EndsWith("/@original"), "edits private response, no channel send");
        Check(!delivered.Body["allowed_mentions"]["parse"].Any(), "mentions suppressed");
        Check(bot.Input.Contains("earlier thread") && bot.Input.Contains("<:US:123>"), "previous bulletin and costume reach model");
        Check(bot.Requests.Any(request => request.Url.Contains("/channels/2/messages")) &&
            !bot.Requests.Any(request => request.Url.Contains("/channels/9")), "command elsewhere reads configured stream, not invoking channel");
        var deliveredAt = store.Load("1-2-3").Through;
        Check(deliveredAt > now.AddMinutes(-1), "checkpoint advances after delivery");
        Check(bot.Requests.Count(request => request.Method == "POST") == 1, "only interaction acknowledgement posts");
        bot = Bot(); bot.History = source;
        await Command(bot, Payload("6h"));
        Check(!bot.Input.Contains("earlier thread") && bot.Input.Contains("background only):\nNone"), "explicit window excludes prior recap context");
        deliveredAt = store.Load("1-2-3").Through;
        bot = Bot(); bot.History = source; bot.FailDelivery = true;
        try { await Command(bot, Payload("6h")); } catch (Exception) { }
        Check(store.Load("1-2-3").Through == deliveredAt, "failed delivery keeps checkpoint");
        bot = Bot(); bot.History = source; bot.FailGeneration = true;
        await Command(bot, Payload("6h"));
        Check(store.Load("1-2-3").Through == deliveredAt, "failed generation keeps checkpoint");
        bot = Bot(); await Command(bot, Payload("invalid"));
        Check(!bot.Requests.Any(request => request.Method == "GET"), "invalid window avoids history/model work");
        bot = Bot(); await Command(bot, Payload());
        Check(bot.Input == null && store.Load("1-2-3").Through == deliveredAt, "empty history needs no model or cursor advance");
        bot = Bot(); var directMessage = Payload(); directMessage.Remove("guild_id");
        await Command(bot, directMessage);
        Check(bot.Requests.Count == 1 && bot.Requests[0].Body["data"].Value<int>("flags") == 64, "server-only validation stays private");
        bot = Bot(); var otherServer = Payload("6h"); otherServer["guild_id"] = "99";
        await Command(bot, otherServer);
        Check(!bot.Requests.Any(request => request.Url.Contains("/messages?")) && bot.Input == null,
            "commands in another server cannot read polbots history");
        bot = Bot(); bot.History = source; bot.Hold = new TaskCompletionSource<bool>();
        var pending = Command(bot, Payload("6h"));
        var second = Bot(); await Command(second, Payload());
        Check(second.Requests.Last().Body.Value<string>("content").Contains("already"), "overlapping requests are bounded");
        bot.Hold.SetResult(true); await pending;
        var schema = JArray.FromObject(typeof(DiscordBotService).GetMethod("BuildSlashCommandsPayload", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(bot, null));
        Check(schema.Any(command => command.Value<string>("name") == "recap"), "recap command registered");
        bot.Configure(new DiscordConfigs());
        schema = JArray.FromObject(typeof(DiscordBotService).GetMethod("BuildSlashCommandsPayload", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(bot, null));
        Check(!schema.Any(command => command.Value<string>("name") == "recap"), "unconfigured recap stays disabled");
        UsageChecks(store, now);
        bot = Bot(new DiscordConfigs()); bot.History = source;
        var limitedUser = Payload("6h"); limitedUser["member"]["user"]["id"] = "44";
        await Command(bot, limitedUser);
        var saved = store.Load("1-2-44");
        var usagePath = Path.Combine(root, "discord-recaps", "1-2-44.json.usage");
        var savedUsage = File.ReadAllText(usagePath);
        var retry = Bot(new DiscordConfigs { DefaultDailyRecapLimit = 1 }); retry.History = source;
        limitedUser["channel_id"] = "9";
        await Command(retry, limitedUser);
        Check(retry.Input == null && !retry.Requests.Any(request => request.Method == "GET") &&
            retry.Requests.Last().Body.Value<string>("content").StartsWith(saved.Bulletin) &&
            retry.Requests.Last().Body.Value<string>("content").Contains("Saved recap"), "cooldown returns saved recap across restart and invocation channels, even at daily limit; no history/model calls");
        Check(store.Load("1-2-44").Through == saved.Through && File.ReadAllText(usagePath) == savedUsage,
            "cache hit changes neither checkpoint, daily quota nor cooldown");
        Check(!store.TryGetCooldownRecap("1-2-44", DateTimeOffset.UtcNow.AddMinutes(6), out _), "expired cooldown no longer serves cache");
        Check(!store.TryGetCooldownRecap("1-2-47", DateTimeOffset.UtcNow, out _), "cache is private per user");
        var holder = Bot(); holder.History = source; holder.Hold = new TaskCompletionSource<bool>();
        var holderPayload = Payload("6h"); holderPayload["member"]["user"]["id"] = "46";
        var held = Command(holder, holderPayload);
        retry = Bot(new DiscordConfigs());
        await Command(retry, limitedUser);
        Check(retry.Requests.Last().Body.Value<string>("content").StartsWith(saved.Bulletin), "cache stays available while another user generates");
        holder.Hold.SetResult(true); await held;
        bot = Bot(new DiscordConfigs { RecapCooldownSeconds = 0, DefaultDailyRecapLimit = 1 });
        bot.History = source; bot.FailGeneration = true;
        limitedUser["member"]["user"]["id"] = "45";
        await Command(bot, limitedUser);
        var dailyRetry = Bot(new DiscordConfigs { RecapCooldownSeconds = 0, DefaultDailyRecapLimit = 1 });
        await Command(dailyRetry, limitedUser);
        Check(dailyRetry.Input == null && !dailyRetry.Requests.Any(request => request.Method == "GET") &&
            dailyRetry.Requests.Last().Body.Value<string>("content").Contains("1/1"), "failed model attempt counts, daily rejection avoids history/model calls");
        var registration = new RecapRegistrationBot();
        registration.Configure(new DiscordConfigs { ApplicationId = "20", BotToken = "test", RecapSourceChannelId = "2",
            SlashCommandGuildIds = new[] { "1" } });
        await Dispatch(registration, "READY", JObject.Parse("{application:{id:'20'},user:{id:'20'},session_id:'test'}"));
        Check(registration.Registrations.Count == 1 && registration.Registrations[0].Commands.Any(command => command.Value<string>("name") == "recap"),
            "fresh gateway session registers recap in configured server");
        await Dispatch(registration, "RESUMED", new JObject());
        Check(registration.Registrations.Count == 2 && registration.Registrations[1].Commands.Any(command => command.Value<string>("name") == "recap"),
            "resumed gateway session refreshes recap registration");
        Console.WriteLine($"{checks} recap regression checks passed.");
    }

    private static void UsageChecks(DiscordRecapService store, DateTimeOffset now)
    {
        var policy = new DiscordParticipationPolicy(new DiscordConfigs { AdminUserIds = new[] { "admin" }, BoosterRoleIds = new[] { "boost" } });
        Check(policy.DailyRecapLimit("1", "regular", null) == 3 && policy.DailyRecapLimit("1", "admin", null) == 30 &&
            policy.DailyRecapLimit("1", "booster", JObject.Parse("{roles:['boost']}")) == 10, "recaps reuse suggestion tier detection");
        policy.Configure(new DiscordConfigs { DefaultDailyRecapLimit = 9, BoosterDailyRecapLimit = 2, AdminDailyRecapLimit = 1, AdminUserIds = new[] { "admin" } });
        Check(policy.DailyRecapLimit("1", "admin", null) == 9 && policy.DailyIdeaLimit("1", "regular", null) == 3,
            "recap tier limits clamp independently from suggestions");
        Check(store.TryBeginRequest("7-8-9", now, 3, 300, out _), "first request admitted");
        Check(!store.TryGetCooldownRecap("7-8-9", now, out _), "cooldown without successful bulletin retains normal retry response");
        Check(store.TryReserveGeneration("7-8-9", now, 3, out _), "first model slot reserved");
        Check(!store.TryBeginRequest("7-8-9", now.AddSeconds(299), 3, 300, out var cooldown) && cooldown.Contains("cooldown"), "five-minute cooldown enforced");
        Check(store.TryBeginRequest("7-8-10", now, 3, 300, out _), "other user has separate cooldown");
        Check(store.TryBeginRequest("7-8-9", now.AddSeconds(300), 3, 300, out _), "cooldown expires at boundary");
        Check(store.TryBeginRequest("7-8-11", now, 1, 0, out _) && store.TryBeginRequest("7-8-11", now, 1, 0, out _) &&
            store.TryReserveGeneration("7-8-11", now, 1, out _), "requests without generation use no daily slots; zero disables cooldown");
        Check(!store.TryBeginRequest("7-8-11", now, 1, 0, out var quota) && quota.Contains("1/1"), "daily limit enforced");
        Check(!store.TryBeginRequest("7-8-12", now, 0, 0, out _), "zero quota disables tier");
        var midnight = new DateTimeOffset(2026, 11, 28, 23, 59, 0, TimeSpan.FromHours(-7));
        Check(store.TryBeginRequest("7-8-13", midnight, 1, 300, out _) &&
            store.TryReserveGeneration("7-8-13", midnight, 1, out _), "nighttime slot reserved");
        Check(!store.TryBeginRequest("7-8-13", midnight.AddMinutes(1), 1, 300, out cooldown) && cooldown.Contains("cooldown"),
            "Phoenix midnight resets quota but preserves active cooldown");
        Check(store.TryBeginRequest("7-8-13", midnight.AddMinutes(5), 1, 300, out _) &&
            store.TryReserveGeneration("7-8-13", midnight.AddMinutes(5), 1, out _), "new Phoenix day restores quota");
    }

    private static RecapBot Bot(DiscordConfigs config = null)
    {
        config = config ?? new DiscordConfigs { RecapCooldownSeconds = 0, DefaultDailyRecapLimit = 100,
            BoosterDailyRecapLimit = 100, AdminDailyRecapLimit = 100 };
        config.RecapSourceChannelId = "2";
        var bot = new RecapBot(); bot.Configure(config); return bot;
    }
    private static JObject Payload(string since = null)
    {
        var payload = JObject.Parse("{id:'10',application_id:'20',token:'test',type:2,guild_id:'1',channel_id:'2',member:{user:{id:'3'}},data:{name:'recap',options:[]}}");
        if (since != null) ((JArray)payload["data"]["options"]).Add(new JObject { ["name"] = "since", ["value"] = since });
        return payload;
    }
    private static JObject Report(DateTimeOffset at, string description, string title, string id = "100") => new JObject
    {
        ["id"] = id, ["webhook_id"] = "5", ["timestamp"] = at.ToString("O"), ["content"] = "",
        ["embeds"] = new JArray(new JObject { ["title"] = title, ["description"] = description, ["color"] = 123 })
    };
    private static Task Command(DiscordBotService bot, JObject payload) => (Task)typeof(DiscordBotService)
        .GetMethod("HandleApplicationCommandAsync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(bot, new object[] { payload });
    private static Task Dispatch(DiscordBotService bot, string type, JObject payload) => (Task)typeof(DiscordBotService)
        .GetMethod("HandleDispatchAsync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(bot, new object[] { type, payload });
    private static void Check(bool passed, string message) { if (!passed) throw new Exception(message); checks++; }
}

sealed class RecapRegistrationBot : DiscordBotService
{
    public List<(string Url, JArray Commands)> Registrations = new List<(string, JArray)>();
    protected override Task SendRestRequestAsync(string url, string method, object payload = null)
    {
        if (method == "PUT") Registrations.Add((url, JArray.FromObject(payload)));
        return Task.CompletedTask;
    }
}

sealed class RecapBot : DiscordBotService
{
    public List<(string Url, string Method, JObject Body)> Requests = new List<(string, string, JObject)>();
    public JArray History = new JArray();
    public string Input;
    public bool FailDelivery, FailGeneration;
    public TaskCompletionSource<bool> Hold;
    protected override Task<JToken> SendRestJsonAsync(string url, string method, object payload = null)
    {
        Requests.Add((url, method, payload == null ? new JObject() : JObject.FromObject(payload)));
        if (url.EndsWith("/channels/2")) return Task.FromResult<JToken>(new JObject { ["guild_id"] = "1" });
        return Task.FromResult<JToken>(History);
    }
    protected override Task SendRestRequestAsync(string url, string method, object payload = null)
    {
        Requests.Add((url, method, JObject.FromObject(payload)));
        if (FailDelivery && method == "PATCH") throw new IOException("Test delivery failure");
        return Task.CompletedTask;
    }
    protected override async Task<string> GenerateRecapAsync(string instructions, string reports)
    {
        Input = reports;
        if (Hold != null) await Hold.Task;
        if (FailGeneration) throw new IOException("Test generation failure");
        return "- <:US:123> USA and 🇫🇷 France are still arguing about the match.";
    }
}
