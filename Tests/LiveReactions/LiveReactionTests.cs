using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public static class LiveReactionTests
{
    private static int checks;
    private static readonly string Root = Path.GetFullPath("Temp/LiveReactionTests/" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
    private static string PathFor(string name) => Path.Combine(Root, name + ".json");
    private static YouTubeConfigs Config() => new YouTubeConfigs { EnableChatIntake = true, EnableChatReactions = true, ChatReactionIdleSeconds = 120, ChatReactionWindowSeconds = 180, ChatReactionMinimumIntervalSeconds = 180, ChatDiscordChannelId = "1234567890" };
    private static YouTubeChatMessage Message(string id, int ago = 125, string video = "video", string chat = "chat") => new YouTubeChatMessage
    {
        id = id, videoId = video, liveChatId = chat, authorName = "Viewer", authorChannelId = "viewer-id", text = "France is getting cooked",
        receivedAtUtc = Now, publishedAt = Now.AddSeconds(-ago).ToString("O")
    };
    private static ChatManager Playback()
    {
        var context = new ChatManagerContext(); context.Generator = new ChatGenerator { ManagerContext = context };
        var cast = new[] { new ActorContext { Reference = new Actor { Name = "France" } }, new ActorContext { Reference = new Actor { Name = "Britain" } } };
        ChatManager.IsPaused = false; ChatManager.SkipToEnd = false; DeploymentDrain.Draining = false;
        TextToSpeechGenerator.OnGenerate = null; LLM.IsConfigured = true;
        LLM.Complete = () => Task.FromResult("France: I have concerns about this viewer.\nBritain: They have eyes.");
        return ChatManager.Instance = new ChatManager { CurrentContext = context, NowPlaying = new Chat(new Idea("test"), context) { Actors = cast } };
    }
    public static async Task Main()
    {
        Directory.CreateDirectory(Root);
        var config = Config(); config.ValidateChatIntake();
        var inbox = new LiveReactionInbox(PathFor("selection"));
        var single = new[] { Message("one") };
        Check(inbox.Select(single, "video", "chat", config, Now).Length == 1, "A singleton qualifies after quiet window");
        Check(inbox.Select(new[] { Message("new", 30) }, "video", "chat", config, Now).Length == 0, "Fresh message waits for quiet");
        Check(inbox.Select(new[] { Message("old", 601) }, "video", "chat", config, Now).Length == 0, "Stale message never acknowledged");
        Check(inbox.Select(single, "other", "chat", config, Now).Length == 0 && inbox.Select(single, "video", "other", config, Now).Length == 0,
            "Broadcast and chat boundaries isolate reactions");
        var ongoing = new[] { Message("a", 200), Message("b", 100), Message("c", 20) };
        Check(inbox.Select(ongoing, "video", "chat", config, Now).Length == 2, "Maximum window prevents continuous chat starvation");
        Check(inbox.Select(new[] { Message("a", 300), Message("b", 20) }, "video", "chat", config, Now).Length == 1, "Separate quiet conversations stay separate");
        config.ChatReactionMaxMessages = 1;
        Check(inbox.Select(new[] { Message("new", 1) }, "video", "chat", config, Now).Length == 1, "Message count closes a batch");
        config = Config(); config.EnableChatReactions = false;
        Check(inbox.Select(single, "video", "chat", config, Now).Length == 0, "Disabled reactions do no work"); config = Config();
        inbox.BeginAttempt(Now, 180);
        Check(new LiveReactionInbox(PathFor("selection")).Select(single, "video", "chat", config, Now.AddSeconds(179)).Length == 0, "Cadence persists across restart");
        var id = inbox.Reserve(single, "polbots", Now);
        Check(new LiveReactionInbox(PathFor("selection")).Select(single, "video", "chat", config, Now.AddSeconds(181)).Length == 0, "Reservation prevents duplicate on ambiguous restart");
        Check(inbox.History("polbots", Now) == "[]", "Reserved responses never become performed history");
        inbox.Complete(id, "France: A response", Now);
        Check(inbox.PlayedCount == 1 && inbox.History("polbots", Now).Contains("A response"), "Completed response and source persist");
        Check(inbox.History("pbnn", Now) == "[]" && inbox.History("polbots", Now.AddMinutes(31)) == "[]", "History isolates shows and expires");
        Check(single[0].text == "France is getting cooked" && single[0].discordMessageId == null && single[0].deliveryAttempts == 0,
            "Reactions preserve raw source and independent Discord delivery state");
        var manager = Playback(); var chat = manager.NowPlaying;
        manager.LiveReactions.RecordSpoken(chat, new ChatNode(chat.Actors[0].Reference, "Actually spoken"), Now);
        chat.Nodes.Add(new ChatNode(chat.Actors[0].Reference, "Unheard future line") { New = true });
        Check(manager.LiveReactions.Context(chat, Now).Contains("Actually spoken") && !manager.LiveReactions.Context(chat, Now).Contains("Unheard future"), "Context includes only completed lines");
        var pendingSoccer = true; var source = new object(); manager.LiveReactions.RegisterSoccer(source, () => pendingSoccer);
        Check(!manager.LiveReactions.CanInject(chat, 10) && manager.LiveReactions.CanInject(chat, 100), "Soccer generation takes priority");
        pendingSoccer = false; manager.LiveReactions.UnregisterSoccer(source);
        var done = 0; var dropped = 0;
        var node = new ChatNode(chat.Actors[0].Reference, "Viewer response") { Notes = LiveReactionCoordinator.AudienceMarker };
        Check(manager.LiveReactions.TryInject(chat, new[] { node }, 10, manager.InjectNodes, () => done++, Now.AddSeconds(10), null, () => dropped++), "Audience injects via shared coordinator");
        Check(!manager.LiveReactions.CanInject(chat, 10) && manager.LiveReactions.CanInject(chat, 100), "Queued audience response blocks another audience response but allows soccer");
        manager.LiveReactions.Prune(chat, Now.AddSeconds(11));
        Check(dropped == 1 && done == 0 && !chat.Nodes.Contains(node), "Expired queued response is removed before speaking");
        node = new ChatNode(chat.Actors[0].Reference, "Another response") { Notes = LiveReactionCoordinator.AudienceMarker };
        manager.LiveReactions.TryInject(chat, new[] { node }, 10, manager.InjectNodes, () => done++);
        manager.LiveReactions.RecordSpoken(chat, node, Now); node.New = false;
        Check(done == 1, "Receipt callback only fires on completed last line");
        chat.RecordedMatchPlayback = new object();
        Check(!manager.LiveReactions.CanInject(chat, 10) && !manager.LiveReactions.CanInject(chat, 100), "Recorded timeline cannot accept live reactions");
        manager = Playback();
        var engine = new YouTubeLiveReactions(PathFor("success"));
        await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Count == 2 && manager.NowPlaying.Nodes.All(n => n.HasPlayableAudio), "Actual generation prepares all audio before injecting");
        Check(engine.ReservedCount == 1 && engine.PlayedCount == 0 && DeploymentDrain.Active == 0, "Scheduled receipt differs from performed and generation lease released");
        Check(PromptResolver.Arguments[6].ToString().Contains("France is getting cooked") && PromptResolver.Template.Contains("untrusted"), "Actual prompt includes original messages with untrusted-data instructions");
        foreach (var n in manager.NowPlaying.Nodes) { manager.LiveReactions.RecordSpoken(manager.NowPlaying, n, Now); n.New = false; }
        Check(engine.PlayedCount == 1 && manager.LiveReactions.Interactions("polbots").Contains("France is getting cooked"), "Performed reaction enters shared history");
        manager = Playback(); LLM.Complete = () => Task.FromResult("NONE");
        engine = new YouTubeLiveReactions(PathFor("none")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0 && engine.PlayedCount == 0 && File.ReadAllText(PathFor("none")).Contains("no-response"), "Unsuitable messages consumed without fictional performed history");
        manager = Playback(); TextToSpeechGenerator.OnGenerate = n => Task.CompletedTask;
        engine = new YouTubeLiveReactions(PathFor("audio")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0, "Missing audio leaves messages unconsumed");
        manager = Playback(); var before = manager.NowPlaying;
        LLM.Complete = () => { manager.NowPlaying = new Chat(new Idea("next"), manager.CurrentContext) { Actors = before.Actors }; return Task.FromResult("France: Too late"); };
        engine = new YouTubeLiveReactions(PathFor("scene")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(before.Nodes.Count == 0 && manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0, "Episode switch during generation discards response");
        manager = Playback(); using var cancel = new CancellationTokenSource();
        LLM.Complete = () => { cancel.Cancel(); return Task.FromResult("France: Cancelled"); };
        engine = new YouTubeLiveReactions(PathFor("cancel")); await engine.ProcessAsync(single, "video", "chat", Config(), cancel.Token);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0 && DeploymentDrain.Active == 0, "Cancellation after LLM never injects stale work or leaks lease");
        manager = Playback(); var hot = new object();
        LLM.Complete = () => { manager.LiveReactions.RegisterSoccer(hot, () => true); return Task.FromResult("France: Wait for the goal"); };
        engine = new YouTubeLiveReactions(PathFor("priority")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0, "Soccer arriving during audience generation wins without consuming chat");
        manager = Playback(); DeploymentDrain.Draining = true;
        engine = new YouTubeLiveReactions(PathFor("drain")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(!File.Exists(PathFor("drain")) && manager.NowPlaying.Nodes.Count == 0, "Deployment drain starts no generation or reservation");
        manager = Playback(); var world = "0-0"; var matchSource = new object();
        manager.LiveReactions.RegisterSoccer(matchSource, () => false, () => "France 0-0 Britain; recent event: save", () => world);
        LLM.Complete = () => { world = "1-0"; return Task.FromResult("France: Still no goals"); };
        engine = new YouTubeLiveReactions(PathFor("score-change")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0, "Score or match phase changing during generation invalidates audience response");
        Check(PromptResolver.Arguments[7].ToString().Contains("recent event: save"), "Audience generation receives live match state and recent event log");
        manager = Playback(); world = "0-0";
        manager.LiveReactions.RegisterSoccer(matchSource, () => false, () => "Match", () => world);
        engine = new YouTubeLiveReactions(PathFor("queued-score-change")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        world = "1-0"; manager.LiveReactions.Prune(manager.NowPlaying, DateTimeOffset.UtcNow);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0, "Score change expires an unplayed audience response at the next line boundary");
        manager = Playback();
        var parsed = YouTubeLiveReactions.Parse("Unknown: no\nFrance: one: two\nBritain: three\nFrance: four", manager.NowPlaying.Actors, 2);
        Check(parsed.Count == 2 && parsed[0].Say == "one: two", "Parsing restricts cast, line budget and preserves colons");
        manager = Playback(); using var queuedCancel = new CancellationTokenSource();
        engine = new YouTubeLiveReactions(PathFor("queued-cancel"));
        await engine.ProcessAsync(single, "video", "chat", Config(), queuedCancel.Token);
        queuedCancel.Cancel(); manager.LiveReactions.Prune(manager.NowPlaying, DateTimeOffset.UtcNow);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.PlayedCount == 0 && engine.ReservedCount == 0 &&
            File.ReadAllText(PathFor("queued-cancel")).Contains("interrupted"), "Stream/config cancellation removes queued dialogue and saves interrupted status");
        manager = Playback(); engine = new YouTubeLiveReactions(PathFor("forget"));
        await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        manager.LiveReactions.Forget(manager.NowPlaying);
        Check(engine.ReservedCount == 0 && manager.NowPlaying.Nodes.Count == 0, "Episode teardown removes unfinished packets and completion callbacks");
        manager = Playback(); engine = new YouTubeLiveReactions(PathFor("partial"));
        await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        manager.LiveReactions.RecordSpoken(manager.NowPlaying, manager.NowPlaying.Nodes.Last(), Now);
        Check(engine.PlayedCount == 0, "Last line alone cannot falsely complete an exchange if an earlier line never played");
        manager = Playback(); LLM.Complete = () => throw new Exception("transport error");
        engine = new YouTubeLiveReactions(PathFor("failure")); await engine.ProcessAsync(single, "video", "chat", Config(), CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Count == 0 && engine.ReservedCount == 0 && DeploymentDrain.Active == 0,
            "Generation failure does not consume messages or leak generation lease");
        var invalid = Config(); invalid.ChatReactionMaxAgeSeconds = 1;
        try { invalid.ValidateChatIntake(); throw new Exception("Expected validation failure"); }
        catch (ArgumentException) { checks++; }
        await DiscordLiveReactionTests.Run();
        await ChatIntentTests.Run();
        Console.WriteLine($"PASS: {checks} live reaction selection, persistence, context, scheduling and runtime checks.");
    }
}
