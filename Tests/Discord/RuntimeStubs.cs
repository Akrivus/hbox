// External boundaries only: production policy, ledger and bot dispatch are compiled above.
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
namespace UnityEngine
{
    public class Object
    {
        public bool Destroyed;
        public static bool operator ==(Object left, Object right)
        {
            var leftNull = ReferenceEquals(left, null) || left.Destroyed;
            var rightNull = ReferenceEquals(right, null) || right.Destroyed;
            return leftNull || rightNull ? leftNull && rightNull : ReferenceEquals(left, right);
        }
        public static bool operator !=(Object left, Object right) => !(left == right);
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
    public class MonoBehaviour : Object
    {
        public object Parent;
        public T GetComponentInParent<T>() where T : class => Parent as T;
        public void StartCoroutine(System.Collections.IEnumerator routine) { }
    }
    public class WaitForEndOfFrame { }
    public static class Mathf { public static int Max(int a, int b) => Math.Max(a, b); }
    public static class Debug
    {
        public static readonly System.Collections.Generic.List<string> Warnings = new System.Collections.Generic.List<string>();
        public static void Log(string message) { }
        public static void LogWarning(string message) { Warnings.Add(message); }
    }
    public static class Application
    {
        public static string persistentDataPath;
        public static event Func<bool> wantsToQuit;
        public static void Quit() { }
    }
    public static class SystemInfo { public static string operatingSystemFamily => "Test"; }
}
namespace TMPro
{
    public class TMP_Text : UnityEngine.Object { public string text; }
}
namespace Utilities.WebSockets
{
    public enum OpCode { Text }
    public enum State { Open }
    public enum CloseStatusCode { Normal }
    public class DataFrame { public OpCode Type; public string Text; }
    public interface IWebSocket : IDisposable
    {
        State State { get; }
        void Close();
        Task CloseAsync();
        Task SendAsync(string text);
    }
    public class WebSocket : IWebSocket
    {
        public WebSocket(string url) { }
        public State State => State.Open;
        public event Action OnOpen;
        public event Action<DataFrame> OnMessage;
        public event Action<Exception> OnError;
        public event Action<CloseStatusCode, string> OnClose;
        public void Dispose() { }
        public void Close() { }
        public Task CloseAsync() => Task.CompletedTask;
        public Task SendAsync(string text) => Task.CompletedTask;
        public Task ConnectAsync(CancellationToken token) => Task.CompletedTask;
    }
}
public class ChatManagerContext
{
    public string Key = "polbots";
    public static ChatManagerContext Current = new ChatManagerContext();
    public ConfigManager ConfigManager = new ConfigManager();
}
public class ChatManager
{
    public static ChatManager Instance = new ChatManager();
    public ChatManagerContext CurrentContext = new ChatManagerContext();
}
public sealed class DiscordLiveReactionRuntime
{
    public static void RefreshSnapshot() { }
    public static readonly System.Collections.Generic.List<LiveReactionMessage> Captured = new System.Collections.Generic.List<LiveReactionMessage>();
    public static DiscordLiveReactionRuntime Open(string botId) => new DiscordLiveReactionRuntime();
    public bool Capture(LiveReactionMessage message, string contextKey)
    {
        if (string.IsNullOrWhiteSpace(contextKey) || Captured.Exists(row => row.id == message.id && row.conversationId == message.conversationId)) return false;
        message.contextKey = contextKey; Captured.Add(message); return true;
    }
    public void Tick(DiscordLiveReactionConfigs settings, CancellationToken token, Func<bool> current,
        Func<LiveReactionMessage, CancellationToken, Task<bool>> submitScene = null) { }
    public void FailStorage() { }
}
public class DiscordPostedMessage { public string id; public string channel_id; }
public class DiscordMessageRef { }
public class ReplayDiscordBinding { public string channelKey = "test"; public string slug = "replay"; }
public class ReplayStatusRecord
{
    public string channelKey, slug, title, context, synopsis, discordChannelId, discordMessageId;
    public int timesReplayed;
    public bool eligibleNow;
    public int upVotes; public int downVotes; public int voteScore => upVotes - downVotes;
}
public static class FolderSource
{
    public static ReplayStatusRecord Counts = new ReplayStatusRecord();
    public static readonly System.Collections.Generic.List<ReplayStatusRecord> RatingCandidates = new System.Collections.Generic.List<ReplayStatusRecord>();
    public static System.Collections.Generic.IReadOnlyList<ReplayStatusRecord> GetReplayVotingCandidates() => RatingCandidates;
    public static ReplayStatusRecord ApplyReplayRating(string channel, string slug, int up, int down)
    {
        var row = RatingCandidates.Find(candidate => candidate.channelKey == channel && candidate.slug == slug);
        if (row == null) return null;
        row.upVotes = Math.Max(0, row.upVotes + up); row.downVotes = Math.Max(0, row.downVotes + down);
        return row;
    }
    public static ReplayDiscordBinding FindReplayByDiscordMessage(string message, string channel)
    {
        var row = RatingCandidates.Find(candidate => candidate.discordMessageId == message && candidate.discordChannelId == channel);
        return row != null ? new ReplayDiscordBinding { channelKey = row.channelKey, slug = row.slug } : message == "replay" ? new ReplayDiscordBinding() : null;
    }
    public static ReplayStatusRecord ApplyVote(string channel, string slug, int up, int down, string source, string message)
    {
        var row = RatingCandidates.Find(candidate => candidate.channelKey == channel && candidate.slug == slug);
        if (row != null) return ApplyReplayRating(channel, slug, up, down);
        Counts.upVotes += up; Counts.downVotes += down; return Counts;
    }
}
public enum PitchStatus { Draft, PostedForVote, Approved, Rejected, Expired, QueuedAsIdea }
public class PitchCandidate
{
    public WebSourceDocument source;
    public string discordBotApplicationId, discordMessageId, discordChannelId;
    public bool discordPinRemoved;
    public PitchStatus status;
    public string id, channelKey, context, expiresAtUtc, createdAtUtc;
    public int upVotes, downVotes, voteScore;
    public int approvalScore = 100;
}
public static class PitchDiscordPublisher { public static object BuildEmbed(PitchCandidate candidate) => new { title = "Submission pitch" }; }
public class PitchCandidateStore
{
    public static readonly System.Collections.Generic.List<PitchCandidate> PrivatePitches = new System.Collections.Generic.List<PitchCandidate>();
    public static bool IsOpenDiscordVote(PitchCandidate candidate) => candidate != null && candidate.status == PitchStatus.PostedForVote &&
        !string.IsNullOrWhiteSpace(candidate.discordMessageId) && !string.IsNullOrWhiteSpace(candidate.discordChannelId) &&
        (string.IsNullOrWhiteSpace(candidate.expiresAtUtc) || (DateTimeOffset.TryParse(candidate.expiresAtUtc, out var expiry) && expiry > DateTimeOffset.UtcNow));
    public static System.Collections.Generic.IReadOnlyList<PitchCandidate> GetVoteableDiscordPitches() => PrivatePitches.FindAll(IsOpenDiscordVote);
    public static readonly System.Collections.Generic.HashSet<string> ResumableVotes = new System.Collections.Generic.HashSet<string>();
    public static bool CanResumeDiscordVote(string channel, string message) => ResumableVotes.Contains(channel + "/" + message);
    public static void ConfirmDiscordUnpin(PitchCandidate candidate) => candidate.discordPinRemoved = true;
    public PitchCandidate Saved;
    public void Save(PitchCandidate candidate) => Saved = candidate;
    public System.Collections.Generic.IReadOnlyList<DiscordMessageRef> GetPostedPitchMessages(string channel, string exclude) => Array.Empty<DiscordMessageRef>();
    public static ReplayStatusRecord Counts = new ReplayStatusRecord();
    public static bool TryApplyVote(string message, string channel, int up, int down, string source, string discordUserId = null, System.Collections.Generic.IEnumerable<string> knownUpvoters = null, bool requireOpen = false)
    {
        var candidate = PrivatePitches.Find(value => value.discordMessageId == message && value.discordChannelId == channel);
        if (candidate != null)
        {
            if (requireOpen && !IsOpenDiscordVote(candidate)) return false;
            candidate.upVotes += up; candidate.downVotes += down; candidate.voteScore = candidate.upVotes - candidate.downVotes;
            if (candidate.voteScore >= candidate.approvalScore) candidate.status = PitchStatus.QueuedAsIdea;
            return true;
        }
        if (message != "pitch") return false; Counts.upVotes += up; Counts.downVotes += down; return true;
    }
}
public class Channel { public bool active; public string slug; public string name; public string context; }
public static class ServerSource
{
    public static string LastReviewGenerator;
    public static string CurrentContextKey = "polbots";
    public static string[] RegisteredGenerators = { "polbots-default", "pbnn-default", "romebots-default" };
    public static string ResolveYouTubePitchGenerator(string requested) => YouTubeConfigs.ResolveGeneratorSlug(requested, CurrentContextKey, RegisteredGenerators);
    public static Task<bool> SubmitForReviewAsync(string slug, WebSourceDocument source, DiscordSubmissionChannelConfigs settings,
        Func<bool> current, Func<PitchCandidate, PitchCandidateStore, Task> publish, CancellationToken token)
    {
        LastReviewGenerator = slug;
        return Task.FromResult(QueueSubmission(slug, source, settings, current, publish));
    }
    public static readonly System.Collections.Generic.List<Idea> Ideas = new System.Collections.Generic.List<Idea>();
    public static bool AcceptIdeas = true;
    public static bool AcceptSubmissions = true;
    public static readonly System.Collections.Generic.List<(WebSourceDocument Source, DiscordSubmissionChannelConfigs Settings, Func<bool> Current, Func<PitchCandidate, PitchCandidateStore, Task> Publish)> Submissions = new System.Collections.Generic.List<(WebSourceDocument, DiscordSubmissionChannelConfigs, Func<bool>, Func<PitchCandidate, PitchCandidateStore, Task>)>();
    public static bool QueueSubmission(string slug, WebSourceDocument source, DiscordSubmissionChannelConfigs settings, Func<bool> current, Func<PitchCandidate, PitchCandidateStore, Task> publish)
    {
        if (!AcceptSubmissions) return false;
        Submissions.Add((source, settings, current, publish));
        return true;
    }
    public static Channel[] GetChannelSnapshot() => new[] { new Channel { slug = "show-default", name = "Default", context = "Show", active = true } };
    public static bool QueueIdea(string slug, Idea idea)
    {
        if (!AcceptIdeas) return false;
        Ideas.Add(idea);
        return true;
    }
}
public static class DeploymentDrain
{
    public static bool IsDraining;
    public static int ActiveGenerations;
    public static bool TryBeginGeneration() { if (IsDraining) return false; ActiveGenerations++; return true; }
    public static void EndGeneration() { ActiveGenerations--; }
}
public static class DiscordRecapGenerator
{
    public static Task<string> GenerateAsync(string instructions, string reports, Func<string, Task> progress = null) => throw new Exception("Unexpected live recap generation");
}
