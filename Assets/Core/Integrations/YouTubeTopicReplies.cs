using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

// Independent of pitching and on-air receipts. A public acknowledgment confirms intake, never approval.
public sealed class YouTubeTopicReplies
{
    private sealed class Receipt
    {
        public string key;
        public string status;
        public string replyId;
        public string text;
    }
    private sealed class State
    {
        public string day;
        public int attempts;
        public DateTimeOffset nextReplyAtUtc;
        public List<Receipt> receipts = new List<Receipt>();
    }
    private readonly string path;
    private readonly IYouTubeChatReplyClient client;
    private readonly Func<DateTimeOffset> clock;
    private readonly DateTimeOffset startedAtUtc;
    private State state;
    private DateTimeOffset retrySetupAtUtc;
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
    public string Status { get; private set; } = "Waiting for an active YouTube chat";
    public int SentCount => state.receipts.Count(r => r.status == "sent");
    public YouTubeTopicReplies(string path, IYouTubeChatReplyClient client, Func<DateTimeOffset> clock = null)
    {
        this.path = Path.GetFullPath(path); this.client = client; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        startedAtUtc = this.clock();
        state = File.Exists(this.path) ? JsonConvert.DeserializeObject<State>(File.ReadAllText(this.path)) : new State();
        if (state?.receipts == null || state.receipts.Any(r => string.IsNullOrWhiteSpace(r?.key))) throw new InvalidDataException("Invalid topic reply receipts.");
    }
    private static string Key(YouTubeChatMessage message) => YouTubeChatStore.Identity(message.videoId + "\n" + message.id);
    public string Outcome(YouTubeChatMessage message) => state.receipts.LastOrDefault(r => r.key == Key(message))?.status ?? "not replied";
    public void Reset() { retrySetupAtUtc = default; client.Reset(); }
    private State Copy() => JsonConvert.DeserializeObject<State>(JsonConvert.SerializeObject(state));
    private void Save(State next) { AtomicJsonFile.Write(path, next); state = next; }
    public async Task ProcessAsync(YouTubeConfigs config, string videoId, string liveChatId,
        IReadOnlyList<YouTubeChatMessage> messages, CancellationToken token, string inviteUrl = null)
    {
        if (!gate.Wait(0)) return;
        bool reserved = false; string key = null;
        try
        {
            if (!config.EnableChatIntake || !config.EnableChatTopicReplies) { Status = "Topic replies disabled"; return; }
            config.ValidateTopicReplies();
            if (string.IsNullOrWhiteSpace(videoId) || string.IsNullOrWhiteSpace(liveChatId)) { Status = "Waiting for an active YouTube chat"; return; }
            var now = clock();
            if (now < retrySetupAtUtc) return;
            if (now < state.nextReplyAtUtc) { Status = "Waiting for the YouTube reply rate limit"; return; }
            var day = now.ToOffset(TimeSpan.FromHours(-7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (state.day == day && state.attempts >= config.ChatReplyDailyLimit) { Status = "Daily YouTube reply limit reached; intake and pitching continue"; return; }
            var used = new HashSet<string>(state.receipts.Select(r => r.key));
            var message = messages.Where(m => m.videoId == videoId && m.liveChatId == liveChatId && !config.IsChatBotAuthor(m.authorChannelId) &&
                m.receivedAtUtc >= startedAtUtc && Published(m) >= now.AddSeconds(-config.ChatReplyMaxAgeSeconds) &&
                Published(m) <= now && ChatIntentRouter.IsTopicCommand(m.text) && !used.Contains(Key(m)))
                .OrderBy(m => m.receivedAtUtc).ThenBy(m => m.id, StringComparer.Ordinal).FirstOrDefault();
            if (message == null) { Status = "Waiting for a new !topic request"; return; }
            Status = "Authorizing the HBOX YouTube reply channel";
            await client.PrepareAsync(config, token); token.ThrowIfCancellationRequested();
            if (clock() - Published(message) > TimeSpan.FromSeconds(config.ChatReplyMaxAgeSeconds)) { Status = "Topic request expired before reply authorization completed"; return; }
            now = clock(); day = now.ToOffset(TimeSpan.FromHours(-7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            key = Key(message);
            var next = Copy();
            if (next.day != day) { next.day = day; next.attempts = 0; }
            next.attempts++; next.nextReplyAtUtc = now.AddSeconds(config.ChatReplyMinimumIntervalSeconds);
            var text = ReplyText(message, config.EnableChatPitches, inviteUrl);
            next.receipts.Add(new Receipt { key = key, status = "reserved", text = text });
            Save(next); reserved = true; // Persist BEFORE a non-idempotent outbound write; never automatically retry uncertain sends.
            token.ThrowIfCancellationRequested();
            Status = "Posting YouTube topic acknowledgment";
            var id = await client.SendAsync(liveChatId, text, token);
            if (string.IsNullOrWhiteSpace(id)) throw new YouTubeChatReplyException("YouTube did not confirm the reply ID");
            next = Copy(); var receipt = next.receipts.Single(r => r.key == key); receipt.status = "sent"; receipt.replyId = id; Save(next);
            Status = "YouTube topic acknowledgment sent";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { Status = reserved ? "Reply cancelled or outcome uncertain; reservation prevents duplicate posting" : "Reply cancelled before posting"; }
        catch (Exception error)
        {
            var safe = error is YouTubeChatReplyException || error is YouTubeConfigs.ChatConfigurationException ? error.Message : error.GetType().Name;
            Status = (reserved ? "Reply failed or outcome uncertain; not automatically reposting: " : "YouTube reply setup unavailable: ") + safe;
            retrySetupAtUtc = clock().AddMinutes(5);
        }
        finally { gate.Release(); }
    }
    private static DateTimeOffset Published(YouTubeChatMessage message) =>
        DateTimeOffset.TryParse(message.publishedAt, out var at) && at <= message.receivedAtUtc ? at : message.receivedAtUtc;
    public static string ReplyText(YouTubeChatMessage message, bool pitchingEnabled, string inviteUrl = null)
    {
        var name = System.Text.RegularExpressions.Regex.Replace((message.authorName ?? "").Trim().TrimStart('@'), @"[^\p{L}\p{M}\p{N} _.'-]", "").Trim();
        if (name.Length > 40) name = name.Substring(0, char.IsHighSurrogate(name[39]) ? 39 : 40);
        var prefix = string.IsNullOrWhiteSpace(name) ? "" : "@" + name + " ";
        if (!string.IsNullOrWhiteSpace(inviteUrl))
        {
            var invite = DiscordPremiereState.NormalizeInviteUrl(inviteUrl);
            var acknowledgment = string.IsNullOrWhiteSpace(ChatIntentRouter.Content(message.text)) ? "Use !topic followed by your scene idea."
                : pitchingEnabled ? "Topic received for review; approval required." : "Topic suggestions are paused. Please try later.";
            return prefix + acknowledgment + " Join Discord: " + invite;
        }
        if (string.IsNullOrWhiteSpace(ChatIntentRouter.Content(message.text))) return prefix + "Use !topic followed by your scene idea.";
        return prefix + (pitchingEnabled ? "Topic received for review. It still needs approval before it can become a scene."
            : "Topic suggestions are currently paused. Please try again later.");
    }
}
