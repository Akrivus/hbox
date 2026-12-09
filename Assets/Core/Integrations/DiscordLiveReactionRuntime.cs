using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

// Opened and ticked on Unity's main thread. Multiple scene-local sessions for the same bot share one runtime.
public sealed class DiscordLiveReactionRuntime
{
    private static readonly Dictionary<string, DiscordLiveReactionRuntime> runtimes = new Dictionary<string, DiscordLiveReactionRuntime>(StringComparer.OrdinalIgnoreCase);
    private readonly string path;
    private readonly Dictionary<string, LiveReactionMessage> messages;
    private readonly AudienceLiveReactions reactions;
    private readonly LiveReactionInbox inbox;
    private Task work = Task.CompletedTask;
    private Task sceneWork = Task.CompletedTask;
    private string lastSceneOutcome;
    private string storageError;
    public string Status => storageError ?? reactions.Status;
    private static object snapshot = Array.Empty<object>();
    public static object Snapshot => Volatile.Read(ref snapshot);
    public static void RefreshSnapshot() => PublishSnapshot();
    private static void PublishSnapshot() => Volatile.Write(ref snapshot, runtimes.Values.Select(runtime => new
    {
        botUserId = Path.GetFileName(Path.GetDirectoryName(runtime.path)),
        status = runtime.Status, receivedCount = runtime.messages.Count, sharedPerformedCount = runtime.reactions.PlayedCount,
        lastOutcome = runtime.reactions.LastOutcome, lastAttemptAtUtc = runtime.reactions.LastAttemptAtUtc,
        scenePitchOutcome = runtime.lastSceneOutcome
    }).ToArray());
    private DiscordLiveReactionRuntime(string path)
    {
        this.path = path;
        var loaded = File.Exists(path) ? JsonConvert.DeserializeObject<LiveReactionMessage[]>(File.ReadAllText(path)) : Array.Empty<LiveReactionMessage>();
        if (loaded == null || loaded.Any(m => m == null || m.source != "discord" || string.IsNullOrWhiteSpace(m.id)))
            throw new InvalidDataException("Invalid Discord live mention archive.");
        messages = loaded.GroupBy(LiveReactionInbox.Key).ToDictionary(group => group.Key, group => group.First());
        // Preserve the original YouTube receipt path; all audience sources share its cadence and performed history.
        var ledgerPath = Path.Combine(Application.persistentDataPath, "youtube-chat", "live-reactions.json");
        reactions = new AudienceLiveReactions(ledgerPath); inbox = LiveReactionInbox.Open(ledgerPath);
    }
    public static DiscordLiveReactionRuntime Open(string botUserId)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(botUserId ?? "", "^[0-9]{5,25}$")) throw new ArgumentException("Invalid Discord bot ID.");
        var path = Path.GetFullPath(Path.Combine(Application.persistentDataPath, "discord-live-reactions", botUserId, "messages.json"));
        if (!runtimes.TryGetValue(path, out var runtime)) runtimes[path] = runtime = new DiscordLiveReactionRuntime(path);
        return runtime;
    }
    public bool Capture(LiveReactionMessage message, string contextKey)
    {
        if (storageError != null || string.IsNullOrWhiteSpace(contextKey) || messages.ContainsKey(LiveReactionInbox.Key(message))) return false;
        message.contextKey = contextKey;
        var next = messages.Values.Where(m => m.receivedAtUtc >= DateTimeOffset.UtcNow.AddHours(-1)).Append(message)
            .OrderByDescending(m => m.receivedAtUtc).Take(500).ToArray();
        LiveReactionStorage.Write(path, next);
        messages.Clear(); foreach (var row in next) messages[LiveReactionInbox.Key(row)] = row;
        PublishSnapshot();
        return true;
    }
    public void Tick(DiscordLiveReactionConfigs config, CancellationToken token, Func<bool> routeCurrent,
        Func<LiveReactionMessage, CancellationToken, Task<bool>> submitScene = null)
    {
        PublishSnapshot();
        if (storageError != null || token.IsCancellationRequested || config?.Enabled != true || !routeCurrent()) return;
        var contextKey = ChatManager.Instance?.CurrentContext?.Key;
        if (string.IsNullOrWhiteSpace(contextKey)) return;
        var eligible = messages.Values.Where(m => m.contextKey == contextKey && config.ChannelIds.Contains(m.conversationId) &&
            LiveReactionInbox.Time(m) >= DateTimeOffset.UtcNow.AddSeconds(-config.MaxAgeSeconds)).OrderBy(m => m.publishedAtUtc).ToArray();
        if (config.EnableScenePitches && submitScene != null && sceneWork.IsCompleted && inbox.SceneReviewReady(DateTimeOffset.UtcNow))
        {
            var scene = eligible.FirstOrDefault(m => ChatIntentRouter.Classify(m.text) == ChatMessageIntent.Scene && !inbox.Contains(m));
            if (scene != null) sceneWork = ReviewScene(scene, config, token, routeCurrent, submitScene);
        }
        if (!work.IsCompleted) return;
        foreach (var group in eligible.GroupBy(m => (m.scope, m.conversationId)))
        {
            var batch = group.ToArray();
            if (!reactions.Ready(batch, "discord", group.Key.scope, group.Key.conversationId, config)) continue;
            work = reactions.ProcessAsync(batch, "discord", group.Key.scope, group.Key.conversationId, config, token, routeCurrent);
            PublishSnapshot();
            break;
        }
    }
    private async Task ReviewScene(LiveReactionMessage scene, DiscordLiveReactionConfigs config, CancellationToken token,
        Func<bool> current, Func<LiveReactionMessage, CancellationToken, Task<bool>> submit)
    {
        try
        {
            if (DeploymentDrain.IsDraining) return;
            inbox.BeginSceneAttempt(DateTimeOffset.UtcNow, config.ScenePitchMinimumIntervalSeconds);
            lastSceneOutcome = "Scene request entering normal pitch review";
            var processed = await submit(scene, token);
            if (token.IsCancellationRequested || !current()) return;
            if (processed)
            {
                var id = inbox.Reserve(new[] { scene }, scene.contextKey, DateTimeOffset.UtcNow); inbox.Skip(id, "scene-processed");
            }
            lastSceneOutcome = processed ? "Scene request processed by normal pitch review" : "Scene review unavailable; request retained for retry";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { lastSceneOutcome = "Scene review cancelled"; }
        catch (Exception) { lastSceneOutcome = "Scene review failed; request retained for retry"; }
        finally { PublishSnapshot(); }
    }
    public void FailStorage()
    {
        storageError = "Discord live reaction storage failed; intake is stopped until restart";
        PublishSnapshot();
        Debug.LogWarning(storageError);
    }
}
