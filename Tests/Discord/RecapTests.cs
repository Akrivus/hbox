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
        store.Save("1-polbots-3", now.AddHours(-2), "earlier thread");
        Check(new DiscordRecapService(Path.Combine(root, "discord-recaps")).Load("1-polbots-3").Bulletin == "earlier thread", "checkpoint survives restart");
        Check(DiscordRecapService.ResolveSince(null, now, store.Load("1-polbots-3")) == now.AddHours(-2), "default resumes checkpoint");
        Check(store.Load("1-polbots-4") == null, "checkpoints are per user");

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
        var largeReports = await DiscordRecapService.ReadReportsAsync("2", now.AddHours(-2), now,
            _ => Task.FromResult<JToken>(new JArray(Report(now.AddHours(-1), new string('x', 60001), "Actor"))));
        Check(largeReports.Length > 60000, "old report limit no longer blocks full-window batching");
        try
        {
            await DiscordRecapService.ReadReportsAsync("2", now.AddHours(-2), now,
                _ => Task.FromResult<JToken>(new JArray(Report(now.AddHours(-1), new string('x', DiscordRecapService.MaxReportChars + 1), "Actor"))));
            throw new Exception("Accepted oversized input");
        }
        catch (InvalidOperationException) { checks++; }
        await BatchingChecks(now);
        Check(DiscordRecapService.FormatBulletin(new string('x', 5000), now.AddHours(-1), now).Length <= 1850, "Discord output bound");
        Check(DiscordRecapService.FormatBulletin("- First beat.\n\n \n- Second beat.", now.AddHours(-1), now)
            .EndsWith("- First beat.\n- Second beat."), "blank lines between bulletin bullets are removed");

        var bot = Bot();
        bot.History = source;
        var otherChannel = Payload(); otherChannel["channel_id"] = "9";
        await Command(bot, otherChannel);
        Check(bot.Requests[0].Body.Value<int>("type") == 5 && bot.Requests[0].Body["data"].Value<int>("flags") == 64, "private defer before retrieval");
        var delivered = bot.Requests.Last();
        Check(delivered.Method == "PATCH" && delivered.Url.EndsWith("/@original"), "edits private response, no channel send");
        Check(!delivered.Body["allowed_mentions"]["parse"].Any(), "mentions suppressed");
        Check(bot.Input.Contains("earlier thread") && bot.Input.Contains("<:US:123>"), "previous bulletin and costume reach model");
        Check(bot.LocalReads == 1 && !bot.Requests.Any(request => request.Method == "GET"), "command anywhere reads local archive with no Discord history requests");
        var deliveredAt = store.Load("1-polbots-3").Through;
        Check(deliveredAt > now.AddMinutes(-1), "checkpoint advances after delivery");
        Check(bot.Requests.Count(request => request.Method == "POST") == 1, "only interaction acknowledgement posts");
        bot = Bot(); bot.History = source;
        await Command(bot, Payload("6h"));
        Check(!bot.Input.Contains("earlier thread") && bot.Input.Contains("background only):\nNone"), "explicit window excludes prior recap context");
        deliveredAt = store.Load("1-polbots-3").Through;
        bot = Bot(); bot.History = source; bot.FailDelivery = true;
        try { await Command(bot, Payload("6h")); } catch (Exception) { }
        Check(store.Load("1-polbots-3").Through == deliveredAt, "failed delivery keeps checkpoint");
        var undelivered = store.LoadPending("1-polbots-3");
        Check(undelivered != null, "failed delivery preserves completed bulletin on disk");
        bot = Bot(); bot.History = source; bot.FailGeneration = true;
        await Command(bot, Payload("6h"));
        Check(bot.Input == null && !bot.Requests.Any(request => request.Method == "GET") &&
            store.Load("1-polbots-3").Through == undelivered.Through && store.LoadPending("1-polbots-3") == null,
            "retry collects saved bulletin without history/model calls and commits only after delivery");
        deliveredAt = store.Load("1-polbots-3").Through;
        bot = Bot(); bot.History = source; bot.FailGeneration = true;
        await Command(bot, Payload("6h"));
        Check(store.Load("1-polbots-3").Through == deliveredAt, "failed generation keeps checkpoint");
        bot = Bot(); await Command(bot, Payload("invalid"));
        Check(!bot.Requests.Any(request => request.Method == "GET"), "invalid window avoids history/model work");
        bot = Bot(); await Command(bot, Payload());
        Check(bot.Input == null && store.Load("1-polbots-3").Through == deliveredAt, "empty history needs no model or cursor advance");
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
        Check(schema.Any(command => command.Value<string>("name") == "recap"), "missing source config cannot silently unregister recap");
        bot.Requests.Clear();
        await Command(bot, Payload());
        Check(bot.LocalReads > 0 && !bot.Requests.Any(request => request.Method == "GET"),
            "default recap reads local reports without a Discord source channel setting");
        var queued = Bot(new DiscordConfigs()); queued.PendingReports = 2;
        var queuedPayload = Payload("24h"); queuedPayload["member"]["user"]["id"] = "765";
        await Command(queued, queuedPayload);
        Check(queued.Input == null && queued.Requests.Last().Body.Value<string>("content").Contains("still being prepared") &&
            !File.Exists(Path.Combine(root, "discord-recaps", "1-polbots-765.json.usage")), "pending reports use no cooldown or model quota");
        await EpisodeReportTests.Run(root);
        UsageChecks(store, now);
        await PersistenceChecks(root, now);
        bot = Bot(new DiscordConfigs()); bot.History = source;
        var limitedUser = Payload("6h"); limitedUser["member"]["user"]["id"] = "44";
        await Command(bot, limitedUser);
        var saved = store.Load("1-polbots-44");
        var usagePath = Path.Combine(root, "discord-recaps", "1-polbots-44.json.usage");
        var savedUsage = File.ReadAllText(usagePath);
        var retry = Bot(new DiscordConfigs { DefaultDailyRecapLimit = 1 }); retry.History = source;
        limitedUser["channel_id"] = "9";
        await Command(retry, limitedUser);
        Check(retry.Input == null && !retry.Requests.Any(request => request.Method == "GET") &&
            retry.Requests.Last().Body.Value<string>("content").StartsWith(saved.Bulletin) &&
            retry.Requests.Last().Body.Value<string>("content").Contains("Saved recap"), "cooldown returns saved recap across restart and invocation channels, even at daily limit; no history/model calls");
        Check(store.Load("1-polbots-44").Through == saved.Through && File.ReadAllText(usagePath) == savedUsage,
            "cache hit changes neither checkpoint, daily quota nor cooldown");
        Check(!store.TryGetCooldownRecap("1-polbots-44", DateTimeOffset.UtcNow.AddMinutes(6), out _), "expired cooldown no longer serves cache");
        Check(!store.TryGetCooldownRecap("1-polbots-47", DateTimeOffset.UtcNow, out _), "cache is private per user");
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
        registration.Configure(new DiscordConfigs { ApplicationId = "20", BotToken = "test", SlashCommandGuildIds = new[] { "1" } });
        await Dispatch(registration, "RESUMED", new JObject());
        Check(registration.Registrations.Last().Commands.Any(command => command.Value<string>("name") == "recap"),
            "another show config without recap source preserves recap registration");
        bot = Bot(); bot.History = source; bot.Hold = new TaskCompletionSource<bool>();
        var gatewayPayload = Payload("6h"); gatewayPayload["member"]["user"]["id"] = "88";
        var pendingInteraction = Dispatch(bot, "INTERACTION_CREATE", gatewayPayload);
        Check(!pendingInteraction.IsCompleted && bot.Requests[0].Body.Value<int>("type") == 5 &&
            bot.Requests[0].Body["data"].Value<int>("flags") == 64,
            "full gateway path defers privately while slow generation is still running");
        bot.Hold.SetResult(true); await pendingInteraction;
        bot = Bot(); bot.FailAcknowledgment = true;
        var warningCount = UnityEngine.Debug.Warnings.Count;
        await Dispatch(bot, "INTERACTION_CREATE", gatewayPayload);
        Check(bot.Input == null && bot.Requests.Count == 1 && UnityEngine.Debug.Warnings.Count == warningCount + 1,
            "failed initial acknowledgment is observed and stops history/model work");
        Check(!UnityEngine.Debug.Warnings.Last().Contains("secret-in-error-message"), "callback failure logs never expose exception URLs or tokens");
        bot = Bot(); bot.History = source; bot.FailProgress = true;
        gatewayPayload["member"]["user"]["id"] = "89";
        await Dispatch(bot, "INTERACTION_CREATE", gatewayPayload);
        Check(bot.Input != null && bot.Requests.Last().Body.Value<string>("content").StartsWith("**polbots bulletin**") &&
            store.Load("1-polbots-89") != null, $"failed interim progress edit does not prevent final delivery or checkpoint save (generated={bot.Input != null}, last={bot.Requests.Last().Body.Value<string>("content")}, warning={UnityEngine.Debug.Warnings.LastOrDefault()})");
        await ReplyWindowChecks();
        bot = Bot(); bot.History = source; bot.Hold = new TaskCompletionSource<bool>(); bot.ReplyExpiry = new TaskCompletionSource<bool>();
        gatewayPayload["member"]["user"]["id"] = "90";
        var lateJob = Dispatch(bot, "INTERACTION_CREATE", gatewayPayload);
        bot.ReplyExpiry.SetResult(true);
        await bot.ReplyNotice.Task;
        bot.Hold.SetResult(true); await lateJob;
        Check(store.LoadPending("1-polbots-90") != null && store.Load("1-polbots-90") == null &&
            bot.Requests.Last().Body.Value<string>("content").StartsWith("Your recap is still processing"),
            "work outlasting reply window saves result without an expired final edit or checkpoint advance");
        var lateUsagePath = Path.Combine(root, "discord-recaps", "1-polbots-90.json.usage");
        var lateUsage = File.ReadAllText(lateUsagePath);
        bot = Bot(new DiscordConfigs { DefaultDailyRecapLimit = 0 });
        await Dispatch(bot, "INTERACTION_CREATE", gatewayPayload);
        Check(bot.Input == null && !bot.Requests.Any(request => request.Method == "GET") &&
            store.LoadPending("1-polbots-90") == null && store.Load("1-polbots-90") != null && File.ReadAllText(lateUsagePath) == lateUsage,
            "completed late recap survives bot restart and can be collected even at quota without another charge");
        Check(DeploymentDrain.ActiveGenerations == 0, "finished, failed and late recap paths release deployment drain enrollment");
        DeploymentDrain.IsDraining = true;
        try
        {
            bot = Bot(); gatewayPayload["member"]["user"]["id"] = "91";
            await Dispatch(bot, "INTERACTION_CREATE", gatewayPayload);
            Check(bot.Input == null && !bot.Requests.Any(request => request.Method == "GET") &&
                bot.Requests.Last().Body.Value<string>("content").Contains("preparing to restart"),
                "deployment drain prevents new recap work without using model or history");
        }
        finally { DeploymentDrain.IsDraining = false; }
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

    private static async Task PersistenceChecks(string root, DateTimeOffset now)
    {
        var directory = Path.Combine(root, "recap-persistence");
        const string key = "7-polbots-999";
        var store = new DiscordRecapService(directory);
        store.Save(key, now.AddHours(-1), "Previous checkpoint");
        store.SavePending(key, now, "Previous pending bulletin");
        Check(store.TryBeginRequest(key, now, 1, 0, out _), "Persistence fixture starts with unused model quota");
        int replacements = 0; var waits = new List<int>();
        var retrying = new DiscordRecapService(directory, (path, value) =>
        {
            var original = File.ReadAllText(path); var attempts = 0;
            AtomicJsonFile.Write(path, value, (temporary, destination, backup) =>
            {
                replacements++; attempts++;
                if (attempts <= 2)
                {
                    Check(File.ReadAllText(destination) == original, "Transient replacement failure preserves complete previous JSON");
                    throw new IOException("Unable to remove the file to be replaced.", unchecked((int)0x80070497));
                }
                File.Replace(temporary, destination, backup);
            }, waits.Add);
        });
        retrying.Save(key, now, "New checkpoint");
        retrying.SavePending(key, now.AddMinutes(1), "New pending bulletin");
        Check(retrying.TryReserveGeneration(key, now, 1, out _), "Usage write retries the reproduced Windows replacement error");
        var reloaded = new DiscordRecapService(directory);
        Check(replacements >= 9 && waits.Count >= 6 && waits.All(wait => wait >= 20 && wait <= 320) &&
            reloaded.Load(key).Bulletin == "New checkpoint" && reloaded.LoadPending(key).Bulletin == "New pending bulletin",
            "Usage, checkpoints and pending bulletins all recover from transient locks and survive restart");
        Check(!reloaded.TryReserveGeneration(key, now, 1, out var quota) && quota.Contains("1/1"),
            "Retrying the disk commit never reserves a model generation more than once");

        var checkpointPath = Path.Combine(directory, key + ".json");
        var checkpointBefore = File.ReadAllText(checkpointPath);
        var pendingBefore = reloaded.LoadPending(key);
        int failures = 0; waits.Clear();
        var permanentlyLocked = new DiscordRecapService(directory, (path, value) => AtomicJsonFile.Write(path, value,
            (temporary, destination, backup) => { failures++; throw new IOException("Sharing violation", unchecked((int)0x80070020)); }, waits.Add));
        try { permanentlyLocked.CommitPending(key, pendingBefore); throw new Exception("Expected exhausted replacement attempts"); }
        catch (IOException) { checks++; }
        Check(failures == 6 && waits.Sum() == 620 && File.ReadAllText(checkpointPath) == checkpointBefore && reloaded.LoadPending(key) != null,
            "Exhausted bounded retries retain both previous checkpoint and recoverable pending bulletin");
        reloaded.CommitPending(key, pendingBefore);
        Check(reloaded.Load(key).Bulletin == "New pending bulletin" && reloaded.LoadPending(key) == null,
            "Pending bulletin can commit after the lock clears");

        failures = 0; waits.Clear();
        var committed = File.ReadAllText(checkpointPath);
        try
        {
            AtomicJsonFile.Write(checkpointPath, new { invalid = "must not replace checkpoint" },
                (temporary, destination, backup) => { failures++; throw new IOException("Disk full", unchecked((int)0x80070070)); }, waits.Add);
            throw new Exception("Expected permanent disk failure");
        }
        catch (IOException) { checks++; }
        Check(failures == 1 && waits.Count == 0 && File.ReadAllText(checkpointPath) == committed,
            "Permanent disk errors fail immediately without deleting or truncating the last checkpoint");

        using (var reader = new FileStream(checkpointPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var release = Task.Run(async () => { await Task.Delay(60); reader.Dispose(); });
            store.Save(key, now.AddMinutes(2), "After real reader lock");
            await release;
        }
        Check(store.Load(key).Bulletin == "After real reader lock", "Actual Windows reader lock clears without losing the recap write");
    }

    private static async Task ReplyWindowChecks()
    {
        Check(DiscordRecapService.HistoryRequestDelay("0", "5") >= TimeSpan.FromSeconds(5), "exhausted history bucket waits for reset");
        Check(DiscordRecapService.HistoryRequestDelay("9", "5") >= TimeSpan.FromSeconds(0.5), "history reads are spread across remaining bucket allowance");
        Check(DiscordRecapService.HistoryRequestDelay(null, null) == TimeSpan.Zero &&
            DiscordRecapService.HistoryRequestDelay("0", "NaN") == TimeSpan.Zero, "missing or invalid rate headers do not cause invalid waits");
        var edits = new List<string>();
        var expire = new TaskCompletionSource<bool>();
        using (var reply = new DiscordRecapReplyWindow(message => { edits.Add(message); return Task.CompletedTask; },
            token => expire.Task, () => throw new Exception("Unexpected reply failure")))
        {
            var monitoring = reply.MonitorAsync();
            await reply.SendAsync("batch progress");
            expire.SetResult(true); await monitoring;
            Check(!await reply.SendAsync("late final", true) && edits.Count == 2 && edits.Last().Contains("save the completed bulletin"),
                "reply window closes with collection instructions and refuses late edits");
        }
        edits.Clear();
        using (var reply = new DiscordRecapReplyWindow(message => { edits.Add(message); return Task.CompletedTask; },
            token => Task.Delay(System.Threading.Timeout.Infinite, token), () => throw new Exception("Unexpected reply failure")))
        {
            var monitoring = reply.MonitorAsync();
            Check(await reply.SendAsync("finished bulletin", true), "completed bulletin delivered while reply is valid");
            await monitoring;
            Check(edits.Count == 1, "completion cancels later timeout notice");
        }
    }

    private static async Task BatchingChecks(DateTimeOffset now)
    {
        var emojiText = new string('x', 47999) + "😀" + new string('y', 48000);
        var chunks = DiscordRecapService.SplitBatches(emojiText, DiscordRecapService.BatchInputChars);
        Check(string.Concat(chunks) == emojiText && chunks.All(chunk => chunk.Length <= DiscordRecapService.BatchInputChars &&
            !char.IsHighSurrogate(chunk[chunk.Length - 1]) && !char.IsLowSurrogate(chunk[0])), "batch split preserves every character and emoji without exceeding size");
        var calls = new List<(string Instructions, string Input)>();
        var shortInput = DiscordRecapService.BuildInput("a report", now.AddDays(-1), now, "earlier bulletin");
        var output = await DiscordRecapService.GenerateBatchedAsync("FINAL PROMPT", shortInput, (instructions, input) =>
        {
            calls.Add((instructions, input)); return Task.FromResult("short bulletin");
        });
        Check(output == "short bulletin" && calls.Count == 1 && calls[0].Input == shortInput && calls[0].Instructions == "FINAL PROMPT",
            "small windows keep original single-call generation");
        var records = new[] { "EARLY", "MIDDLE", "LATE" }.Select(label =>
            $"[{now:O}] <:actor:123> Actor\n{label}\n" + new string('x', 40000));
        var raw = string.Join("\n\n", records);
        var inputWindow = DiscordRecapService.BuildInput(raw, now.AddDays(-1), now, "earlier bulletin");
        calls.Clear();
        var stages = new List<string>();
        output = await DiscordRecapService.GenerateBatchedAsync("FINAL PROMPT", inputWindow, (instructions, input) =>
        {
            calls.Add((instructions, input));
            if (instructions.StartsWith("FINAL PROMPT"))
            {
                Check(new[] { "EARLY", "MIDDLE", "LATE" }.All(input.Contains), "final synthesis receives early, middle and late developments");
                return Task.FromResult("full day bulletin");
            }
            return Task.FromResult(string.Join("; ", new[] { "EARLY", "MIDDLE", "LATE" }.Where(input.Contains)) + " <:actor:123> Actor");
        }, stage => { stages.Add(stage); return Task.CompletedTask; });
        Check(stages.Count == 4 && stages[0].Contains("batch 1/3") && stages[2].Contains("batch 3/3") &&
            stages.Last().Contains("final"), "progress reports each batch and final synthesis in order");
        Check(output == "full day bulletin" && calls.Count == 4 && calls.All(call => call.Input.Length <= DiscordRecapService.BatchInputChars),
            "large window batches into bounded calls plus one final bulletin");
        Check(calls.All(call => call.Input.Contains("earlier bulletin") && call.Input.Contains(now.AddDays(-1).ToString("O"))),
            "all batches and final synthesis keep original window and prior context");
        Check(calls.Take(calls.Count - 1).All(call => call.Input.Contains("<:actor:123>")), "source emoji identity reaches each batch");
        calls.Clear();
        await DiscordRecapService.GenerateBatchedAsync("FINAL PROMPT",
            DiscordRecapService.BuildInput(new string('x', 500000), now.AddDays(-1), now, null), (instructions, input) =>
        {
            calls.Add((instructions, input)); return Task.FromResult(instructions.StartsWith("FINAL PROMPT") ? "final" : new string('s', 5900));
        });
        Check(calls.Any(call => call.Input.Contains("reduction pass 2")) && calls.All(call => call.Input.Length <= DiscordRecapService.BatchInputChars),
            "many batch summaries are recursively reduced before final synthesis");
        calls.Clear();
        output = await DiscordRecapService.GenerateBatchedAsync("FINAL PROMPT",
            DiscordRecapService.BuildInput(new string('x', 200000), now.AddDays(-1), now, null), (instructions, input) =>
        {
            calls.Add((instructions, input));
            return Task.FromResult(instructions.StartsWith("FINAL PROMPT") ? "completed bulletin" : new string('n', 20904));
        });
        Check(output == "completed bulletin" && calls.Any(call => call.Input.Contains("reduction pass 2")) &&
            calls.All(call => call.Input.Length <= DiscordRecapService.BatchInputChars),
            "live 20904-character batch responses are reduced again instead of rejected by the old 6000-character guard");
        var attempts = 0;
        try
        {
            await DiscordRecapService.GenerateBatchedAsync("FINAL PROMPT", inputWindow, (instructions, input) =>
            { attempts++; return Task.FromResult(""); });
            throw new Exception("Accepted empty batch summary");
        }
        catch (InvalidOperationException) { Check(attempts == 1, "failed batch aborts without partial synthesis"); }
        attempts = 0;
        stages.Clear();
        var fetched = await DiscordRecapService.ReadReportsAsync("2", now.AddDays(-1), now, url =>
        {
            attempts++;
            if (attempts == 51) return Task.FromResult<JToken>(new JArray(Report(now.AddHours(-23), "oldest covered report", "Actor", "1")));
            return Task.FromResult<JToken>(new JArray(Enumerable.Range(0, 100).Select(i => new JObject
            {
                ["id"] = (100000 - attempts * 100 - i).ToString(), ["timestamp"] = now.AddHours(-1).ToString("O"), ["content"] = "ordinary dialogue"
            })));
        }, stage => { stages.Add(stage); return Task.CompletedTask; });
        Check(attempts == 51 && fetched.Contains("oldest covered report"), "24-hour scan continues beyond old 5000-message ceiling");
        Check(stages.Count == 11 && stages.Last().Contains("5,001") && stages.Last().Contains("1 character"),
            "history progress is throttled and reports scan/report counts");
    }

    private static RecapBot Bot(DiscordConfigs config = null)
    {
        config = config ?? new DiscordConfigs { RecapCooldownSeconds = 0, DefaultDailyRecapLimit = 100,
            BoosterDailyRecapLimit = 100, AdminDailyRecapLimit = 100 };
        config.SlashCommandGuildIds = new[] { "1" };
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
    public int LocalReads;
    public int PendingReports;
    public string Input;
    protected override Task<EpisodeReportWindow> ReadLocalReportsAsync(string channel, DateTimeOffset since, DateTimeOffset through)
    {
        LocalReads++;
        var window = new EpisodeReportWindow { CoverageStartedAtUtc = since, PendingReports = PendingReports };
        foreach (var message in History)
        foreach (var embed in message["embeds"] ?? new JArray())
            window.Reports.Add(new AiredEpisodeReport {
                Report = new EpisodeReport { Summary = embed.Value<string>("description"),
                    Cast = new List<EpisodeReportActor> { new EpisodeReportActor { Name = embed.Value<string>("title"), Costume = "<:US:123>" } } },
                Airings = new List<EpisodeReportAiring> { new EpisodeReportAiring { CompletedAtUtc = since.AddMinutes(1) } }
            });
        return Task.FromResult(window);
    }

    public bool FailDelivery, FailGeneration, FailAcknowledgment, FailProgress;
    public TaskCompletionSource<bool> Hold;
    public TaskCompletionSource<bool> ReplyExpiry;
    public TaskCompletionSource<bool> ReplyNotice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override Task WaitForRecapReplyWindowAsync(System.Threading.CancellationToken token) =>
        ReplyExpiry?.Task ?? base.WaitForRecapReplyWindowAsync(token);
    protected override Task<JToken> SendRestJsonAsync(string url, string method, object payload = null)
    {
        Requests.Add((url, method, payload == null ? new JObject() : JObject.FromObject(payload)));
        if (url.EndsWith("/channels/2")) return Task.FromResult<JToken>(new JObject { ["guild_id"] = "1" });
        return Task.FromResult<JToken>(History);
    }
    protected override Task SendRestRequestAsync(string url, string method, object payload = null)
    {
        Requests.Add((url, method, JObject.FromObject(payload)));
        if (FailAcknowledgment && method == "POST") throw new IOException("secret-in-error-message");
        if (FailProgress && method == "PATCH" && JObject.FromObject(payload).Value<string>("content").StartsWith("Reading"))
            throw new IOException("Test progress edit failure");
        if (FailDelivery && method == "PATCH") throw new IOException("Test delivery failure");
        if (method == "PATCH" && JObject.FromObject(payload).Value<string>("content").StartsWith("Your recap is still processing"))
            ReplyNotice.TrySetResult(true);
        return Task.CompletedTask;
    }
    protected override async Task<string> GenerateRecapAsync(string instructions, string reports, Func<string, Task> progress = null)
    {
        Input = reports;
        if (Hold != null) await Hold.Task;
        if (FailGeneration) throw new IOException("Test generation failure");
        return "- <:US:123> USA and 🇫🇷 France are still arguing about the match.";
    }
}
