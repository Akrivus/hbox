using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public static class ChatIntentTests
{
    public static async Task Run()
    {
        int checks = 0; void Check(bool condition, string label) { if (!condition) throw new Exception(label); checks++; }
        foreach (var text in new[] { "DO YOU GUYS FART", "do you guys fart in a scene?", "do you like the episode?", "hello", "France is getting cooked", "Can Honduras join?", "I liked that scene", "What is an episode?", "!react make a scene where France debates Britain", "make me laugh" })
            Check(ChatIntentRouter.Classify(text) == ChatMessageIntent.Reaction, "Ordinary chatter and explicit quick reactions bypass scene pitching: " + text);
        foreach (var text in new[] { "!scene Honduras joins", "!idea Britain meets France", "topic: Honduras joins", "make a scene where France debates Britain", "could you guys write an episode about tariffs", "have France argue with Britain", "I want a scene about bananas", "I'd love to see France debate Britain" })
            Check(ChatIntentRouter.Classify(text) == ChatMessageIntent.Scene, "Explicit production requests enter scene pitching: " + text);
        Check(ChatIntentRouter.Classify("!scene") == ChatMessageIntent.Ignore && ChatIntentRouter.Classify("https://example.com") == ChatMessageIntent.Ignore,
            "Empty requests and bare links do not generate content");
        var defaults = new YouTubeConfigs();
        Check(defaults.ChatReactionIdleSeconds == 15 && defaults.ChatReactionMinimumIntervalSeconds == 60, "Sparse-chat defaults are 15 quiet seconds and 60-second cooldown");

        var root = Path.GetFullPath("Temp/LiveReactionTests/intent-" + Guid.NewGuid().ToString("N"));
        UnityEngine.Application.persistentDataPath = root;
        var context = new ChatManagerContext(); context.Generator = new ChatGenerator { ManagerContext = context };
        var cast = new[] { new ActorContext { Reference = new Actor { Name = "France" } } };
        var manager = ChatManager.Instance = new ChatManager { CurrentContext = context, NowPlaying = new Chat(new Idea("test"), context) { Actors = cast } };
        ChatManager.IsPaused = false; ChatManager.SkipToEnd = false; DeploymentDrain.Draining = false; TextToSpeechGenerator.OnGenerate = null;
        LiveReactionMessage Message(string id, string text) => new LiveReactionMessage { id = id, source = "discord", scope = "1111111111:3333333333", conversationId = "4444444444",
            authorId = "5555555555", authorName = "@NewViewer", text = text, publishedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-20), receivedAtUtc = DateTimeOffset.UtcNow };
        var quick = Message("quick", "DO YOU GUYS FART"); var scene = Message("scene", "!scene France debates Britain");
        var options = new LiveReactionOptions { Enabled = true };
        var path = Path.Combine(root, "reactions.json"); var engine = new AudienceLiveReactions(path); var calls = 0;
        LLM.Complete = () => Task.FromResult(++calls == 1 ? "NONE" : "SHOUTOUT: NewViewer\nFrance: My emissions are classified.");
        await engine.ProcessAsync(new[] { quick, scene }, "discord", quick.scope, quick.conversationId, options, CancellationToken.None);
        var ledger = LiveReactionInbox.Open(path);
        Check(calls == 2 && manager.NowPlaying.Nodes.Count == 1 && manager.NowPlaying.Nodes[0].Say.StartsWith("For NewViewer in chat:"),
            "Fart question retries a model NONE and gets a named, spoken shoutout");
        Check(manager.NowPlaying.Nodes[0].HasPlayableAudio && !ledger.Contains(scene) && ledger.Contains(quick),
            "Only the quick message becomes a voiced interrupt; scene request is untouched by reaction receipt");
        Check(quick.authorName == "@NewViewer" && quick.text == "DO YOU GUYS FART", "Attribution never rewrites archived input");
        manager.LiveReactions.RecordSpoken(manager.NowPlaying, manager.NowPlaying.Nodes[0], DateTimeOffset.UtcNow); manager.NowPlaying.Nodes[0].New = false;
        Check(ledger.PlayedCount == 1 && ledger.History("polbots", DateTimeOffset.UtcNow).Contains("For NewViewer in chat"), "Performed shoutout is retained in actual spoken history");
        ledger.BeginAttempt(DateTimeOffset.UtcNow.AddMinutes(-10), 60);
        await engine.ProcessAsync(new[] { quick, scene }, "discord", quick.scope, quick.conversationId, options, CancellationToken.None);
        Check(calls == 2, "Scene request is never converted into an interrupt after quick acknowledgement finishes");

        LLM.Complete = () => Task.FromResult("SHOUTOUT: NotTheViewer\nFrance: Hello there.");
        var fallback = new AudienceLiveReactions(Path.Combine(root, "fallback.json")); var newQuick = Message("fallback", "hello");
        await fallback.ProcessAsync(new[] { newQuick }, "discord", quick.scope, quick.conversationId, options, CancellationToken.None);
        Check(manager.NowPlaying.Nodes.Last().Say.StartsWith("For a viewer in chat:"), "Model-invented names cannot be attributed to an actual viewer");
        manager.LiveReactions.Forget(manager.NowPlaying);

        var runtime = DiscordLiveReactionRuntime.Open("1111111111"); var cfg = new DiscordLiveReactionConfigs { Enabled = true, ChannelIds = new[] { quick.conversationId } };
        var pitchCalls = 0; LLM.Complete = () => throw new Exception("A scene request must never call the interrupt generator");
        runtime.Capture(scene, "polbots");
        runtime.Tick(cfg, CancellationToken.None, () => true, (m,t) => { pitchCalls++; return Task.FromResult(true); });
        var shared = LiveReactionInbox.Open(Path.Combine(root, "youtube-chat", "live-reactions.json"));
        Check(pitchCalls == 1 && shared.Outcome(scene) == "scene-processed" && manager.NowPlaying.Nodes.Count == 0,
            "Discord scene request goes through the pitch callback, never interrupt generation");
        runtime.Tick(cfg, CancellationToken.None, () => true, (m,t) => { pitchCalls++; return Task.FromResult(true); });
        Check(pitchCalls == 1, "Processed scene requests are not repitched on later ticks");
        var failedScene = Message("failed-scene", "!scene Britain invades the moon"); runtime.Capture(failedScene, "polbots");
        shared.BeginSceneAttempt(DateTimeOffset.UtcNow.AddMinutes(-10), 180);
        runtime.Tick(cfg, CancellationToken.None, () => true, (m,t) => { pitchCalls++; return Task.FromResult(false); });
        Check(!shared.Contains(failedScene) && !shared.SceneReviewReady(DateTimeOffset.UtcNow), "Unavailable scene review retains input with a durable retry budget");
        var previousBase = PromptResolver.BasePath;
        PromptResolver.BasePath = Path.Combine(root, "prompt-vault");
        manager.LiveReactions.Forget(manager.NowPlaying);
        try
        {
            calls = 0;
            LLM.Complete = () => { calls++; return Task.FromResult("NONE"); };
            var requiredMessage = Message("required-prompt", "hello");
            async Task<AudienceLiveReactions> Attempt(string name)
            {
                var result = new AudienceLiveReactions(Path.Combine(root, "required-" + name + ".json"));
                await result.ProcessAsync(new[] { requiredMessage }, "discord", quick.scope, quick.conversationId, options, CancellationToken.None);
                return result;
            }
            var absent = await Attempt("absent");
            Check(calls == 0 && absent.Status.Contains("Missing required live reaction prompt") && absent.ReservedCount == 0,
                "Missing vault prompt never invokes model or consumes the viewer message");
            var promptFolder = Path.Combine(PromptResolver.BasePath, "polbots", "Prompts", "Live Reactions");
            Directory.CreateDirectory(promptFolder);
            var dialoguePath = Path.Combine(promptFolder, "Dialogue Generation.md");
            var retryPath = Path.Combine(promptFolder, "Acknowledgement Retry.md");
            File.WriteAllText(dialoguePath, "  \n");
            var blank = await Attempt("blank");
            Check(calls == 0 && blank.Status.Contains("Empty required live reaction prompt"), "Blank vault prompt never reaches model");
            File.WriteAllText(dialoguePath, "External main prompt");
            var retryAbsent = await Attempt("retry-absent");
            Check(calls == 1 && retryAbsent.Status.Contains("Acknowledgement Retry") && retryAbsent.ReservedCount == 0,
                "Missing retry prompt leaves a model NONE eligible rather than consuming it");
            File.WriteAllText(retryPath, "\n");
            var retryBlank = await Attempt("retry-blank");
            Check(calls == 2 && retryBlank.Status.Contains("Empty required live reaction prompt"), "Blank retry prompt also fails closed");
            File.WriteAllText(retryPath, "External retry prompt");
            LLM.Complete = () => { calls++; return Task.FromResult(PromptResolver.Template == "External retry prompt" ? "France: Hello." : "NONE"); };
            await Attempt("loaded");
            Check(calls == 4 && PromptResolver.Template == "External retry prompt", "Both reaction attempts load their actual vault file content");
            manager.LiveReactions.Forget(manager.NowPlaying);
            File.WriteAllText(dialoguePath, "Edited external main prompt");
            LLM.Complete = () => Task.FromResult(PromptResolver.Template == "Edited external main prompt" ? "France: Updated." : "NONE");
            await Attempt("edited");
            Check(PromptResolver.Template == "Edited external main prompt", "Prompt edits are picked up on the next attempt without rebuilding");
        }
        finally { PromptResolver.BasePath = previousBase; manager.LiveReactions.Forget(manager.NowPlaying); }
        Console.WriteLine($"PASS: {checks} intent separation, required vault prompts, skipped-response recovery, named attribution and Discord scene routing checks.");
    }
}
