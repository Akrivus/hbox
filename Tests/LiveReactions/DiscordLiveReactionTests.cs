using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

public static class DiscordLiveReactionTests
{
    public static async Task Run()
    {
        int checks = 0; void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
        var root = Path.GetFullPath("Temp/LiveReactionTests/discord-" + Guid.NewGuid().ToString("N"));
        UnityEngine.Application.persistentDataPath = root;
        var context = new ChatManagerContext(); context.Generator = new ChatGenerator { ManagerContext = context };
        var actor = new ActorContext { Reference = new Actor { Name = "France" } };
        var manager = ChatManager.Instance = new ChatManager { CurrentContext = context, NowPlaying = new Chat(new Idea("test"), context) { Actors = new[] { actor } } };
        DeploymentDrain.Draining = false; ChatManager.IsPaused = false; ChatManager.SkipToEnd = false; TextToSpeechGenerator.OnGenerate = null;
        var calls = 0; LLM.Complete = () => { calls++; return Task.FromResult("France: I saw that, viewer."); };
        var settings = new DiscordLiveReactionConfigs { Enabled = true, ChannelIds = new[] { "4444444444" } };
        var message = new LiveReactionMessage { source = "discord", scope = "1111111111:3333333333", conversationId = "4444444444", id = "2222222222",
            authorId = "5555555555", authorName = "Regular", text = "France is getting cooked", publishedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-20), receivedAtUtc = DateTimeOffset.UtcNow };
        var runtime = DiscordLiveReactionRuntime.Open("1111111111");
        Check(ReferenceEquals(runtime, DiscordLiveReactionRuntime.Open("1111111111")), "Sessions for same bot share runtime");
        Check(!runtime.Capture(message, null), "No receipt acknowledgment without an active show or saved message");
        Check(runtime.Capture(message, "polbots") && !runtime.Capture(message, "other"), "Capture confirms only a newly saved message for receipt acknowledgment");
        var archive = Path.Combine(root, "discord-live-reactions", "1111111111", "messages.json");
        Check(JArray.Parse(File.ReadAllText(archive)).Count == 1 && message.contextKey == "polbots", "Duplicate gateway replay archived once without changing original target");
        context.Key = "pbnn"; runtime.Tick(settings, CancellationToken.None, () => true);
        Check(calls == 0 && manager.NowPlaying.Nodes.Count == 0, "Mentions admitted for one show do not leak to another"); context.Key = "polbots";
        runtime.Tick(settings, CancellationToken.None, () => true);
        Check(calls == 1 && manager.NowPlaying.Nodes.Count == 1 && manager.NowPlaying.Nodes[0].HasPlayableAudio, "Actual Discord intake generates and queues voiced live reaction without YouTube intake");
        Check(PromptResolver.Arguments[6].ToString().Contains("discord") && PromptResolver.Arguments[6].ToString().Contains("France is getting cooked"), "Shared prompt preserves Discord source attribution");
        var node = manager.NowPlaying.Nodes.Single(); manager.LiveReactions.RecordSpoken(manager.NowPlaying, node, DateTimeOffset.UtcNow); node.New = false;
        var youtube = new YouTubeLiveReactions(Path.Combine(root, "youtube-chat", "live-reactions.json"));
        var yt = new[] { new YouTubeChatMessage { id = "2222222222", videoId = "stream", liveChatId = "ytchat", authorName = "YouTube viewer", text = "hello", publishedAt = DateTimeOffset.UtcNow.AddSeconds(-125).ToString("O"), receivedAtUtc = DateTimeOffset.UtcNow } };
        var ytConfig = new YouTubeConfigs { EnableChatIntake = true, EnableChatReactions = true };
        await youtube.ProcessAsync(yt, "stream", "ytchat", ytConfig, CancellationToken.None);
        Check(calls == 1, "Discord and YouTube share a durable global audience cooldown");
        var ledger = LiveReactionInbox.Open(Path.Combine(root, "youtube-chat", "live-reactions.json"));
        Check(ledger.History("polbots", DateTimeOffset.UtcNow).Contains("discord"), "Completed Discord exchange is durable history");
        ledger.BeginAttempt(DateTimeOffset.UtcNow.AddMinutes(-10), 60);
        await youtube.ProcessAsync(yt, "stream", "ytchat", ytConfig, CancellationToken.None);
        Check(calls == 2 && PromptResolver.Arguments[5].ToString().Contains("France is getting cooked"), "Next YouTube reaction remembers performed Discord exchange");
        Check(LiveReactionInbox.Key(message) != LiveReactionInbox.Key(yt[0]), "IDs from different providers cannot collide");
        var duplicateForAnotherBot = new LiveReactionMessage { source = "discord", scope = "9999999999:3333333333", id = message.id };
        Check(LiveReactionInbox.Key(message) == LiveReactionInbox.Key(duplicateForAnotherBot), "A message mentioning multiple connected bots is globally deduplicated");
        foreach (var n in manager.NowPlaying.Nodes.Where(n => n.New).ToArray()) { manager.LiveReactions.RecordSpoken(manager.NowPlaying, n, DateTimeOffset.UtcNow); n.New = false; }
        ledger.BeginAttempt(DateTimeOffset.UtcNow.AddMinutes(-10), 60);
        runtime.Capture(message, "polbots"); runtime.Tick(settings, CancellationToken.None, () => true);
        Check(calls == 2, "Gateway duplicates do not repeat an already performed Discord exchange");
        var options = new LiveReactionOptions { Enabled = true, MaxMessages = 1 };
        var engine = new AudienceLiveReactions(Path.Combine(root, "parallel-a.json"));
        var other = new AudienceLiveReactions(Path.Combine(root, "parallel-b.json"));
        var hold = new TaskCompletionSource<string>(); LLM.Complete = () => { calls++; return hold.Task; };
        var first = engine.ProcessAsync(new[] { message }, "discord", message.scope, message.conversationId, options, CancellationToken.None);
        await other.ProcessAsync(new[] { message }, "discord", message.scope, message.conversationId, options, CancellationToken.None);
        Check(other.Status.Contains("another audience reaction") && DeploymentDrain.Active == 1, "Shared coordinator prevents simultaneous source generation even with separate ledgers");
        hold.SetResult("France: New live response"); await first;
        manager.LiveReactions.Forget(manager.NowPlaying);
        bool routeCurrent = true; LLM.Complete = () => { routeCurrent = false; return Task.FromResult("France: Old route"); };
        var rerouted = new AudienceLiveReactions(Path.Combine(root, "route.json"));
        await rerouted.ProcessAsync(new[] { message }, "discord", message.scope, message.conversationId, options, CancellationToken.None, () => routeCurrent);
        Check(rerouted.ReservedCount == 0 && manager.NowPlaying.Nodes.Count == 0, "Route invalidation during generation suppresses stale response");
        Check(DeploymentDrain.Active == 0, "Cross-source generation leases always released");
        var lockedPath = Path.Combine(root, "briefly-locked.json");
        LiveReactionStorage.Write(lockedPath, new { version = 1 });
        using (var reader = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var release = Task.Run(async () => { await Task.Delay(40); reader.Dispose(); });
            LiveReactionStorage.Write(lockedPath, new { version = 2 }); await release;
        }
        Check(JObject.Parse(File.ReadAllText(lockedPath)).Value<int>("version") == 2,
            "Atomic storage replacement tolerates brief Windows reader locks");
        Console.WriteLine($"PASS: {checks} Discord archive, shared audience runtime, deduplication and cross-source checks.");
    }
}
