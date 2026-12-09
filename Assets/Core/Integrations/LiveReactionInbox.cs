using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

// Independent of Discord relay and pitch receipts. A reservation is persisted before playback insertion.
public sealed class LiveReactionInbox
{
    public sealed class Receipt
    {
        public string id;
        public string contextKey;
        public string[] messageKeys;
        public string conversation;
        public string response;
        public string status;
        public DateTimeOffset atUtc;
    }
    private sealed class State
    {
        public DateTimeOffset nextAttemptAtUtc;
        public DateTimeOffset nextSceneAttemptAtUtc;
        public List<Receipt> receipts = new List<Receipt>();
    }
    private readonly string path;
    private State state;
    public LiveReactionInbox(string path)
    {
        this.path = Path.GetFullPath(path);
        state = File.Exists(this.path) ? JsonConvert.DeserializeObject<State>(File.ReadAllText(this.path)) : new State();
        if (state?.receipts == null || state.receipts.Any(r => r?.messageKeys == null))
            throw new InvalidDataException("Invalid live reaction receipts.");
    }
    private static readonly Dictionary<string, LiveReactionInbox> opened = new Dictionary<string, LiveReactionInbox>(StringComparer.OrdinalIgnoreCase);
    public static LiveReactionInbox Open(string path)
    {
        var full = Path.GetFullPath(path);
        lock (opened)
        {
            if (!opened.TryGetValue(full, out var inbox)) opened[full] = inbox = new LiveReactionInbox(full);
            return inbox;
        }
    }
    // Preserve existing YouTube receipt identities when adding new sources.
    public static string Key(LiveReactionMessage message) => YouTubeChatStore.Identity(message.source == "discord"
        ? "discord\n" + message.id // Discord message snowflakes are global, including messages mentioning multiple connected bots.
        : (message.source == "youtube" ? "" : message.source + "\n") + message.scope + "\n" + message.id);
    public static string Key(YouTubeChatMessage message) => Key(LiveReactionMessage.FromYouTube(message));
    public static DateTimeOffset Time(LiveReactionMessage message) => message.publishedAtUtc <= message.receivedAtUtc ? message.publishedAtUtc : message.receivedAtUtc;
    public static DateTimeOffset Time(YouTubeChatMessage message) => Time(LiveReactionMessage.FromYouTube(message));
    public static string Limit(string value, int count) => string.IsNullOrEmpty(value) ? "" :
        value.Length <= count ? value : value.Substring(0, char.IsHighSurrogate(value[count - 1]) ? count - 1 : count);
    public static string Conversation(IEnumerable<YouTubeChatMessage> messages) => Conversation(messages.Select(LiveReactionMessage.FromYouTube));
    public static string Conversation(IEnumerable<LiveReactionMessage> messages) => JsonConvert.SerializeObject(messages.Select(m => new
    {
        m.source, messageId = m.id, authorId = m.authorId,
        author = Limit(m.authorName, 100), text = Limit(m.text, 1000), publishedAtUtc = Time(m)
    }));
    public int ReservedCount => state.receipts.Count(r => r.status == "scheduled");
    public int PlayedCount => state.receipts.Count(r => r.status == "played");
    public bool SceneReviewReady(DateTimeOffset now) => now >= state.nextSceneAttemptAtUtc;
    public void BeginSceneAttempt(DateTimeOffset now, int intervalSeconds)
    { var next = Copy(); next.nextSceneAttemptAtUtc = now.AddSeconds(intervalSeconds); Save(next); }
    public bool Contains(LiveReactionMessage message) => state.receipts.Any(r => r.messageKeys.Contains(Key(message)));
    public string Outcome(LiveReactionMessage message) => state.receipts.LastOrDefault(r => r.messageKeys.Contains(Key(message)))?.status ?? "waiting";
    public string WaitReason(IEnumerable<LiveReactionMessage> messages, string source, string scope, string conversationId, LiveReactionOptions config, DateTimeOffset now)
    {
        var fresh = messages.Where(m => m.source == source && m.scope == scope && m.conversationId == conversationId &&
            ChatIntentRouter.Classify(m.text) == ChatMessageIntent.Reaction && !Contains(m) &&
            Time(m) >= now.AddSeconds(-config.MaxAgeSeconds) && Time(m) <= now).ToArray();
        if (fresh.Length == 0) return "No fresh unacknowledged quick chat; scene requests use pitch review";
        if (now < state.nextAttemptAtUtc) return "Audience cooldown: " + Math.Ceiling((state.nextAttemptAtUtc - now).TotalSeconds) + "s remaining";
        return "Waiting for a chat quiet window (up to " + config.IdleSeconds + "s after the last message)";
    }
    public YouTubeChatMessage[] Select(IEnumerable<YouTubeChatMessage> messages, string videoId, string liveChatId,
        YouTubeConfigs config, DateTimeOffset now)
    {
        var original = messages.ToArray();
        var selected = new HashSet<string>(Select(original.Select(LiveReactionMessage.FromYouTube), "youtube", videoId, liveChatId,
            LiveReactionOptions.FromYouTube(config), now).Select(Key));
        return original.Where(m => selected.Contains(Key(m))).OrderBy(Time).ThenBy(m => m.id, StringComparer.Ordinal).ToArray();
    }
    public LiveReactionMessage[] Select(IEnumerable<LiveReactionMessage> messages, string source, string scope, string conversationId,
        LiveReactionOptions config, DateTimeOffset now)
    {
        if (!config.Enabled || string.IsNullOrWhiteSpace(scope) ||
            string.IsNullOrWhiteSpace(conversationId) || now < state.nextAttemptAtUtc) return Array.Empty<LiveReactionMessage>();
        var used = new HashSet<string>(state.receipts.SelectMany(r => r.messageKeys));
        var available = messages.Where(m => m.source == source && m.scope == scope && m.conversationId == conversationId && !used.Contains(Key(m)) &&
            ChatIntentRouter.Classify(m.text) == ChatMessageIntent.Reaction &&
            !string.IsNullOrWhiteSpace(m.text) && Time(m) >= now.AddSeconds(-config.MaxAgeSeconds) && Time(m) <= now)
            .OrderBy(Time).ThenBy(m => m.id, StringComparer.Ordinal).ToArray();
        if (available.Length == 0) return available;
        var batch = new List<LiveReactionMessage>();
        foreach (var message in available)
        {
            if (batch.Count > 0 && (Time(message) - Time(batch.Last()) > TimeSpan.FromSeconds(config.IdleSeconds) ||
                Time(message) - Time(batch[0]) >= TimeSpan.FromSeconds(config.WindowSeconds))) break;
            batch.Add(message);
            if (batch.Count >= config.MaxMessages) break;
        }
        return now - Time(batch.Last()) >= TimeSpan.FromSeconds(config.IdleSeconds) ||
            now - Time(batch[0]) >= TimeSpan.FromSeconds(config.WindowSeconds) || batch.Count >= config.MaxMessages
            ? batch.ToArray() : Array.Empty<LiveReactionMessage>();
    }
    private void Save(State next)
    {
        LiveReactionStorage.Write(path, next);
        state = next;
    }
    private State Copy() => JsonConvert.DeserializeObject<State>(JsonConvert.SerializeObject(state));
    public void BeginAttempt(DateTimeOffset now, int intervalSeconds)
    {
        var next = Copy(); next.nextAttemptAtUtc = now.AddSeconds(intervalSeconds); Save(next);
    }
    public string Reserve(YouTubeChatMessage[] messages, string contextKey, DateTimeOffset now) =>
        Reserve(messages.Select(LiveReactionMessage.FromYouTube).ToArray(), contextKey, now);
    public string Reserve(LiveReactionMessage[] messages, string contextKey, DateTimeOffset now)
    {
        var keys = messages.Select(Key).ToArray();
        if (keys.Length == 0 || state.receipts.Any(r => r.messageKeys.Intersect(keys).Any()))
            throw new InvalidOperationException("Live reaction messages are already reserved.");
        var receipt = new Receipt { id = YouTubeChatStore.Identity(string.Join("\n", keys)), contextKey = contextKey,
            messageKeys = keys, conversation = Conversation(messages), status = "scheduled", atUtc = now };
        var next = Copy(); next.receipts.Add(receipt); Save(next); return receipt.id;
    }
    public void Complete(string id, string spokenResponse, DateTimeOffset now)
    {
        var next = Copy(); var receipt = next.receipts.Single(r => r.id == id);
        receipt.status = "played"; receipt.response = Limit(spokenResponse, 3000); receipt.atUtc = now; Save(next);
    }
    public void Skip(string id, string reason)
    {
        var next = Copy(); var receipt = next.receipts.Single(r => r.id == id);
        receipt.status = reason; Save(next);
    }
    public string History(string contextKey, DateTimeOffset now) => JsonConvert.SerializeObject(state.receipts
        .Where(r => r.status == "played" && r.contextKey == contextKey && r.atUtc >= now.AddMinutes(-30))
        .OrderByDescending(r => r.atUtc).Take(5).Reverse().Select(r => new { r.conversation, r.response, r.atUtc }));
}
