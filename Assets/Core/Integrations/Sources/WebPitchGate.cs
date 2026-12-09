using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

// Compatibility type for callers that construct Reddit sources directly.
[Serializable]
public sealed class RedditPostSource : WebSourceDocument { }

public enum PitchStatus
{
    Draft,
    PostedForVote,
    Approved,
    Rejected,
    Expired,
    QueuedAsIdea
}

[Serializable]
public sealed class PitchCandidate
{
    public string id;
    public WebSourceDocument source;
    public int? minimumVotesToQueue;
    public int? approvalScore;
    public string body;
    public string approvalReason;
    public int discordColor;
    public string channelKey;
    public string context;
    public PitchStatus status;
    public string discordMessageId;
    public string discordChannelId;
    public string discordChannelKey;
    public string discordBotApplicationId;
    public bool discordPinRemoved;
    public List<string> premiereDiscordUserIds = new List<string>();
    public string createdAtUtc;
    public string expiresAtUtc;
    public int upVotes;
    public int downVotes;
    public int voteScore;
    public string queuedAtUtc;
    public string generatorSlug;
}

public sealed class PitchCandidateStore
{
    private static readonly object instanceLock = new object();
    private static readonly Dictionary<string, PitchCandidateStore> instances = new Dictionary<string, PitchCandidateStore>(StringComparer.OrdinalIgnoreCase);

    private readonly object sync = new object();
    private readonly ChatManagerContext context;
    private readonly ChatGenerator generator;
    private readonly string path;
    private int minimumVotesToQueue = 1;
    private int approvalScore = 1;
    private PitchCandidateManifest manifest = new PitchCandidateManifest();

    public static PitchCandidateStore GetOrCreate(ChatManagerContext context, ChatGenerator generator)
    {
        lock (instanceLock)
        {
            if (instances.TryGetValue(context.Key, out var store) && ReferenceEquals(store.context, context))
                return store;
            return new PitchCandidateStore(context, generator);
        }
    }

    public PitchCandidateStore(ChatManagerContext context, ChatGenerator generator)
    {
        this.context = context;
        this.generator = generator;
        path = $"reddit-pitches-{context.Key}.json";
        manifest = Load();

        lock (instanceLock)
            instances[context.Key] = this;
    }

    public void ConfigureVoting(int minimumVotes, int approvalScore)
    {
        minimumVotesToQueue = Mathf.Max(0, minimumVotes);
        this.approvalScore = Mathf.Max(1, approvalScore);
    }

    public bool ContainsSource(string identity)
    {
        lock (sync) return manifest.candidates.Any(candidate => candidate?.source?.Identity == identity);
    }

    public static bool CanResumeDiscordVote(string channelId, string messageId)
    {
        // Consult disk, not just the in-memory store: only durable votes survive shutdown.
        return LoadPersistedCandidates().Any(candidate => candidate.status == PitchStatus.PostedForVote &&
            candidate.discordChannelId == channelId && candidate.discordMessageId == messageId &&
            (string.IsNullOrWhiteSpace(candidate.expiresAtUtc) ||
                (DateTimeOffset.TryParse(candidate.expiresAtUtc, out var expiry) && expiry > DateTimeOffset.UtcNow)));
    }

    public static void ConfirmDiscordUnpin(PitchCandidate candidate)
    {
        PitchCandidateStore store;
        lock (instanceLock) instances.TryGetValue(candidate.channelKey ?? string.Empty, out store);
        if (store == null) return;
        lock (store.sync)
        {
            var saved = store.manifest.candidates.FirstOrDefault(value => value?.id == candidate.id &&
                value.discordMessageId == candidate.discordMessageId && value.discordChannelId == candidate.discordChannelId);
            if (saved == null || saved.discordPinRemoved) return;
            saved.discordPinRemoved = true;
            store.Write();
        }
    }

    public void Save(PitchCandidate candidate)
    {
        if (candidate == null || string.IsNullOrWhiteSpace(candidate.id))
            return;

        StampContext(candidate);

        lock (sync)
        {
            var existing = manifest.candidates.FirstOrDefault(p => string.Equals(p.id, candidate.id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                manifest.candidates.Add(candidate);
            else
                manifest.candidates[manifest.candidates.IndexOf(existing)] = candidate;

            Write();
        }

        if (candidate.status != PitchStatus.PostedForVote)
            DiscordBotService.UnpinPitchMessage(candidate);
    }

    public IReadOnlyList<DiscordMessageRef> GetPostedPitchMessages(string discordChannelId, string excludeMessageId = null)
    {
        if (string.IsNullOrWhiteSpace(discordChannelId))
            return Array.Empty<DiscordMessageRef>();

        lock (sync)
        {
            return manifest.candidates
                .Where(candidate => candidate != null)
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.discordMessageId))
                .Where(candidate => string.Equals(candidate.discordChannelId, discordChannelId, StringComparison.OrdinalIgnoreCase))
                .Where(candidate => string.IsNullOrWhiteSpace(excludeMessageId) || !string.Equals(candidate.discordMessageId, excludeMessageId, StringComparison.OrdinalIgnoreCase))
                .Select(candidate => new DiscordMessageRef
                {
                    channelId = candidate.discordChannelId,
                    messageId = candidate.discordMessageId
                })
                .GroupBy(item => item.messageId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
        }
    }

    public static IReadOnlyList<PitchCandidate> GetPitchStatus(string channelKey = null, int limit = 50)
    {
        var candidates = new Dictionary<string, PitchCandidate>(StringComparer.OrdinalIgnoreCase);

        lock (instanceLock)
        {
            foreach (var candidate in instances.Values.SelectMany(store => store.GetCandidates(null)))
                candidates[$"{candidate.channelKey}:{candidate.id}"] = candidate;
        }

        foreach (var candidate in LoadPersistedCandidates())
            if (!candidates.ContainsKey($"{candidate.channelKey}:{candidate.id}"))
                candidates[$"{candidate.channelKey}:{candidate.id}"] = candidate;

        var query = candidates.Values
            .Where(candidate => candidate != null)
            .Where(candidate => candidate.status != PitchStatus.Rejected && candidate.status != PitchStatus.Expired);

        if (!string.IsNullOrWhiteSpace(channelKey))
            query = query.Where(candidate => string.Equals(candidate.channelKey, channelKey, StringComparison.OrdinalIgnoreCase));

        return query
            .OrderByDescending(candidate => candidate.createdAtUtc)
            .Take(Mathf.Clamp(limit, 1, 200))
            .ToList();
    }

    private IReadOnlyList<PitchCandidate> GetCandidates(string channelKey)
    {
        lock (sync)
        {
            var candidates = manifest.candidates
                .Where(candidate => candidate != null)
                .Where(candidate => candidate.status != PitchStatus.Rejected && candidate.status != PitchStatus.Expired)
                .Select(candidate =>
                {
                    StampContext(candidate);
                    return candidate;
                });

            if (!string.IsNullOrWhiteSpace(channelKey))
                candidates = candidates.Where(candidate => string.Equals(candidate.channelKey, channelKey, StringComparison.OrdinalIgnoreCase));

            return candidates.ToList();
        }
    }

    public static bool IsOpenDiscordVote(PitchCandidate candidate) => candidate != null && candidate.status == PitchStatus.PostedForVote &&
        !string.IsNullOrWhiteSpace(candidate.discordMessageId) && !string.IsNullOrWhiteSpace(candidate.discordChannelId) &&
        (string.IsNullOrWhiteSpace(candidate.expiresAtUtc) ||
            (DateTimeOffset.TryParse(candidate.expiresAtUtc, out var expiry) && expiry > DateTimeOffset.UtcNow));

    public static IReadOnlyList<PitchCandidate> GetVoteableDiscordPitches()
    {
        lock (instanceLock)
            return instances.Values.SelectMany(store => store.GetCandidates(null)).Where(IsOpenDiscordVote)
                .OrderByDescending(candidate => candidate.createdAtUtc).ToList();
    }

    public static bool TryApplyVote(string messageId, string channelId, int upDelta, int downDelta, string source, string discordUserId = null, IEnumerable<string> knownUpvoters = null, bool requireOpen = false)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return false;

        lock (instanceLock)
        {
            foreach (var store in instances.Values)
                if (store.ApplyVoteByDiscordMessage(messageId, channelId, upDelta, downDelta, source, discordUserId, knownUpvoters, requireOpen))
                    return true;
        }

        return false;
    }

    public static PitchCandidate ApplyVote(string channelKey, string id, int upDelta, int downDelta, string source)
    {
        if (string.IsNullOrWhiteSpace(channelKey) || string.IsNullOrWhiteSpace(id))
            return null;
        if (upDelta == 0 && downDelta == 0)
            return null;

        lock (instanceLock)
        {
            if (instances.TryGetValue(channelKey, out var store))
                return store.ApplyVoteById(channelKey, id, upDelta, downDelta, source);

            foreach (var candidateStore in instances.Values)
            {
                var updated = candidateStore.ApplyVoteById(channelKey, id, upDelta, downDelta, source);
                if (updated != null)
                    return updated;
            }
        }

        return null;
    }

    public int ResolveFinishedVotes(int minimumVotes)
    {
        List<PitchCandidate> cleanup;
        var queued = 0;
        lock (sync)
        {
            var changed = false;
            var voteMinimum = Mathf.Max(0, minimumVotes);

            foreach (var candidate in manifest.candidates.Where(candidate => candidate != null && candidate.status == PitchStatus.PostedForVote).ToList())
            {
                if (!IsExpired(candidate))
                    continue;

                ResolveFinishedCandidate(candidate, voteMinimum);
                DeletePollMessage(candidate);
                changed = true;
                if (candidate.status == PitchStatus.QueuedAsIdea)
                    queued++;
            }

            if (changed)
                Write();

            // Reconcile old approvals and retry failed REST requests, including after a restart.
            cleanup = manifest.candidates.Where(candidate => candidate != null && !candidate.discordPinRemoved &&
                candidate.status != PitchStatus.PostedForVote && !string.IsNullOrWhiteSpace(candidate.discordMessageId)).ToList();
        }
        foreach (var candidate in cleanup) DiscordBotService.UnpinPitchMessage(candidate);
        return queued;
    }

    public void QueueCandidate(PitchCandidate candidate, string eventName = "pitch_queued")
    {
        if (candidate == null)
            return;

        StampContext(candidate);

        lock (sync)
        {
            var existing = manifest.candidates.FirstOrDefault(p => string.Equals(p.id, candidate.id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                manifest.candidates.Add(candidate);
            else
                manifest.candidates[manifest.candidates.IndexOf(existing)] = candidate;

            QueueApprovedCandidate(candidate, eventName);
            Write();
        }
    }

    private bool ApplyVoteByDiscordMessage(string messageId, string channelId, int upDelta, int downDelta, string source, string discordUserId, IEnumerable<string> knownUpvoters, bool requireOpen)
    {
        lock (sync)
        {
            var candidate = manifest.candidates.FirstOrDefault(p =>
                string.Equals(p.discordMessageId, messageId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(channelId) || string.Equals(p.discordChannelId, channelId, StringComparison.OrdinalIgnoreCase)));

            if (candidate == null)
                return false;
            if (requireOpen && !IsOpenDiscordVote(candidate)) return false;

            if (candidate.status == PitchStatus.PostedForVote && !IsExpired(candidate))
            {
                if (knownUpvoters != null) candidate.premiereDiscordUserIds = knownUpvoters.Distinct().ToList();
                candidate.premiereDiscordUserIds = candidate.premiereDiscordUserIds ?? new List<string>();
                if (!string.IsNullOrWhiteSpace(discordUserId) && upDelta != 0)
                {
                    candidate.premiereDiscordUserIds.RemoveAll(id => id == discordUserId);
                    if (upDelta > 0) candidate.premiereDiscordUserIds.Add(discordUserId);
                }
            }

            var changed = ApplyVoteToCandidate(candidate, upDelta, downDelta, source);
            if (changed)
                Write();

            return true;
        }
    }

    private PitchCandidate ApplyVoteById(string channelKey, string id, int upDelta, int downDelta, string source)
    {
        lock (sync)
        {
            var candidate = manifest.candidates.FirstOrDefault(p =>
                string.Equals(p.id, id, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(channelKey) || string.Equals(p.channelKey, channelKey, StringComparison.OrdinalIgnoreCase)));

            if (candidate == null)
                return null;

            if (ApplyVoteToCandidate(candidate, upDelta, downDelta, source))
                Write();

            StampContext(candidate);
            return candidate;
        }
    }

    private bool ApplyVoteToCandidate(PitchCandidate candidate, int upDelta, int downDelta, string source)
    {
        if (candidate == null)
            return false;

        if (candidate.status != PitchStatus.PostedForVote)
            return false;

        if (IsExpired(candidate))
            return false;

        candidate.upVotes = Mathf.Max(0, candidate.upVotes + upDelta);
        candidate.downVotes = Mathf.Max(0, candidate.downVotes + downDelta);
        candidate.voteScore = candidate.upVotes - candidate.downVotes;

        Debug.Log($"Pitch vote updated: {candidate.id} -> up {candidate.upVotes}, down {candidate.downVotes}, score {candidate.voteScore}");
        if (HasWinningVote(candidate))
            QueueApprovedCandidate(candidate, "pitch_vote_won");
        return true;
    }

    private void ResolveFinishedCandidate(PitchCandidate candidate, int minimumVotes)
    {
        if (candidate == null || candidate.status == PitchStatus.QueuedAsIdea)
            return;

        candidate.voteScore = Mathf.Max(0, candidate.upVotes) - Mathf.Max(0, candidate.downVotes);
        var totalVotes = Mathf.Max(0, candidate.upVotes) + Mathf.Max(0, candidate.downVotes);
        if (totalVotes < Mathf.Max(0, candidate.minimumVotesToQueue ?? minimumVotes))
            candidate.status = PitchStatus.Expired;
        else if (candidate.voteScore >= (candidate.approvalScore ?? approvalScore))
            QueueApprovedCandidate(candidate);
        else if (candidate.voteScore < 0)
            candidate.status = PitchStatus.Rejected;
        else
            candidate.status = PitchStatus.Expired;
    }

    private bool HasWinningVote(PitchCandidate candidate)
    {
        if (candidate == null || candidate.status != PitchStatus.PostedForVote)
            return false;

        var totalVotes = Mathf.Max(0, candidate.upVotes) + Mathf.Max(0, candidate.downVotes);
        return totalVotes >= (candidate.minimumVotesToQueue ?? minimumVotesToQueue) && candidate.voteScore >= (candidate.approvalScore ?? approvalScore);
    }

    private void QueueApprovedCandidate(PitchCandidate candidate, string eventName = "pitch_queued")
    {
        if (generator == null || candidate.status == PitchStatus.QueuedAsIdea)
            return;

        var idea = PitchToIdeaConverter.Convert(candidate);
        if (!string.IsNullOrWhiteSpace(candidate.generatorSlug) && candidate.generatorSlug != generator.slug)
        {
            if (!ServerSource.QueueIdea(candidate.generatorSlug, idea)) return;
        }
        else generator.AddIdeaToQueue(idea);
        candidate.status = PitchStatus.QueuedAsIdea;
        candidate.queuedAtUtc = DateTime.UtcNow.ToString("O");
        DiscordBotService.UnpinPitchMessage(candidate);
        OperatorTelemetry.RecordEvent(eventName, $"Queued pitch: {PitchCandidateText.GetTitle(candidate)}", context, context.Key);
    }

    private void DeletePollMessage(PitchCandidate candidate)
    {
        if (candidate == null || string.IsNullOrWhiteSpace(candidate.discordMessageId))
            return;

        if (!string.IsNullOrWhiteSpace(candidate.discordBotApplicationId))
        {
            DiscordBotService.DeleteBotPitchMessage(candidate);
            return;
        }

        var contextKey = context?.Key ?? candidate.channelKey;
        DiscordManager.DeleteWebhookMessageForContext(contextKey, candidate.discordChannelKey, candidate.discordMessageId);
    }

    private bool IsExpired(PitchCandidate candidate)
    {
        if (candidate == null || string.IsNullOrWhiteSpace(candidate.expiresAtUtc))
            return false;
        return DateTimeOffset.TryParse(candidate.expiresAtUtc, out var expiresAt) && DateTimeOffset.UtcNow > expiresAt;
    }

    private void StampContext(PitchCandidate candidate)
    {
        if (candidate == null)
            return;
        if (string.IsNullOrWhiteSpace(candidate.channelKey))
            candidate.channelKey = context?.Key ?? string.Empty;
        if (string.IsNullOrWhiteSpace(candidate.context))
            candidate.context = context?.Name ?? string.Empty;
    }

    private PitchCandidateManifest Load()
    {
        try
        {
            if (!File.Exists(path))
                return new PitchCandidateManifest();

            var json = File.ReadAllText(path);
            return JsonConvert.DeserializeObject<PitchCandidateManifest>(json) ?? new PitchCandidateManifest();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"PitchCandidateStore.Load failed for '{path}': {e.Message}");
            return new PitchCandidateManifest();
        }
    }

    private static IEnumerable<PitchCandidate> LoadPersistedCandidates()
    {
        IEnumerable<string> files;

        try
        {
            files = Directory.GetFiles(".", "reddit-pitches-*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"PitchCandidateStore.LoadPersistedCandidates failed to list manifests: {e.Message}");
            yield break;
        }

        foreach (var file in files)
        {
            PitchCandidateManifest fileManifest;

            try
            {
                var json = File.ReadAllText(file);
                fileManifest = JsonConvert.DeserializeObject<PitchCandidateManifest>(json);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"PitchCandidateStore.LoadPersistedCandidates failed for '{file}': {e.Message}");
                continue;
            }

            if (fileManifest?.candidates == null)
                continue;

            var fileChannelKey = Path.GetFileNameWithoutExtension(file)
                .Replace("reddit-pitches-", string.Empty);

            foreach (var candidate in fileManifest.candidates)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.id))
                    continue;
                if (string.IsNullOrWhiteSpace(candidate.channelKey))
                    candidate.channelKey = fileChannelKey;
                if (string.IsNullOrWhiteSpace(candidate.context))
                    candidate.context = fileChannelKey;
                yield return candidate;
            }
        }
    }

    private void Write()
    {
        try
        {
            manifest.candidates = manifest.candidates
                .Where(p => p != null && !string.IsNullOrWhiteSpace(p.id))
                .GroupBy(p => p.id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(p => p.createdAtUtc)
                .Take(200)
                .ToList();

            File.WriteAllText(path, JsonConvert.SerializeObject(manifest, Formatting.Indented));
        }
        catch (Exception e)
        {
            Debug.LogWarning($"PitchCandidateStore.Write failed for '{path}': {e.Message}");
        }
    }

    [Serializable]
    private sealed class PitchCandidateManifest
    {
        public List<PitchCandidate> candidates = new List<PitchCandidate>();
    }
}

public static class PitchToIdeaConverter
{
    public static Idea Convert(PitchCandidate candidate)
    {
        var source = candidate.source;
        var body = new StringBuilder();

        body.AppendLine($"APPROVED {source?.DisplayName.ToUpperInvariant() ?? "WEB"} PITCH");
        body.AppendLine();
        body.AppendLine("SOURCE:");
        body.AppendLine($"Title: {source?.title}");
        body.AppendLine($"Provider: {source?.DisplayName}");
        body.AppendLine($"Author: {source?.author}");
        body.AppendLine($"Source ID: {source?.id}");
        body.AppendLine(source?.Summary());
        body.AppendLine($"Link: {BuildSourceUrl(source)}");
        body.AppendLine();
        body.AppendLine("PITCH CARD:");
        body.AppendLine(PitchCandidateText.GetBody(candidate));
        body.AppendLine();
        body.AppendLine("EVALUATOR APPROVAL:");
        body.AppendLine(string.IsNullOrWhiteSpace(candidate.approvalReason) ? "No evaluator approval reason recorded." : candidate.approvalReason);
        body.AppendLine();
        body.AppendLine("RAW SOURCE TEXT / RESOLUTION RULES:");
        body.AppendLine(string.IsNullOrWhiteSpace(source?.selftext) ? "(No source body.)" : source.selftext);
        body.AppendLine();
        body.AppendLine("SUPPORTING MATERIAL:");
        body.AppendLine(string.IsNullOrWhiteSpace(source?.threadContext) ? "(No mined thread context.)" : source.threadContext);
        body.AppendLine();
        body.AppendLine("GENERATION NOTES:");
        body.AppendLine(source?.GetGenerationNotes(string.IsNullOrWhiteSpace(candidate.channelKey) ? "WWW" : candidate.channelKey));

        // Source identities contain ':'; keep those in the pitch record, not in Windows replay filenames.
        return new Idea(body.ToString(), source?.author ?? "reddit", source?.IdeaSource ?? "web", ReplaySlug(candidate.id))
        {
            Images = source?.images ?? new List<ImageAttachment>(),
            PremiereApprovalId = $"{candidate.channelKey}:{candidate.id}",
            PremiereDiscordUserIds = (candidate.premiereDiscordUserIds ?? new List<string>()).Distinct().ToList()
        };
    }

    public static string BuildSourceUrl(WebSourceDocument source)
    {
        return source?.SourceUrl ?? string.Empty;
    }

    public static string ReplaySlug(string identity) => identity == null ? null : new string(identity.Select(character =>
        char.IsLetterOrDigit(character) || character == '-' || character == '_' || character == '.' ? character : '-').ToArray());
}

public static class PitchDiscordPublisher
{
    public static void Publish(PitchCandidate candidate, PitchCandidateStore store)
    {
        Publish(candidate, store, null);
    }

    public static void Publish(PitchCandidate candidate, PitchCandidateStore store, ChatManagerContext context)
    {
        if (candidate == null || store == null)
            return;

        var embed = BuildEmbed(candidate);

        candidate.status = PitchStatus.PostedForVote;
        var contextKey = context?.Key ?? candidate.channelKey;
        DiscordManager.PutInQueueForContext(contextKey, candidate.discordChannelKey, new DiscordWebhookMessage($"# :new: From {candidate.source?.DisplayName ?? "Web"}!", null, null, embed), posted =>
        {
            if (posted != null)
            {
                var previousPitchMessages = store.GetPostedPitchMessages(posted.channel_id, posted.id);
                candidate.discordMessageId = posted.id;
                candidate.discordChannelId = posted.channel_id;
                candidate.discordPinRemoved = false;
                store.Save(candidate);
                if (candidate.status == PitchStatus.PostedForVote)
                {
                    DiscordBotService.Instance?.PinPitchMessage(posted, previousPitchMessages,
                        () => candidate.status == PitchStatus.PostedForVote);
                    DiscordBotService.Instance?.AddDefaultPitchReactions(posted);
                }
            }
        });

        store.Save(candidate);
    }

    public static DiscordEmbed BuildEmbed(PitchCandidate candidate)
    {
        var source = candidate.source;
        var provider = source?.Provider ?? "reddit";
        return new DiscordEmbed
        {
            Title = Trim(PitchCandidateText.GetTitle(candidate), 250),
            Description = Trim(BuildDescription(candidate), 4000),
            URL = PitchToIdeaConverter.BuildSourceUrl(source),
            Color = source?.brandColor ?? SourceBrand.Color(provider),
            Author = new DiscordEmbedAuthor
            {
                Name = $"From {source?.DisplayName ?? "Reddit"}",
                URL = provider == "youtube" ? "https://www.youtube.com" : provider == "reddit" ? "https://www.reddit.com" : provider == "discord" ? "https://discord.com" : "https://polymarket.com",
                Icon = source?.logoUrl ?? SourceBrand.Logo(provider)
            },
            Thumbnail = new DiscordEmbedThumbnail { URL = source?.logoUrl ?? SourceBrand.Logo(provider) }
        };
    }

    private static string BuildDescription(PitchCandidate candidate)
    {
        var pitch = PitchCandidateText.GetPitch(candidate);
        var cast = PitchCandidateText.GetCast(candidate);
        var reason = string.IsNullOrWhiteSpace(candidate.approvalReason) ? "No evaluator approval reason recorded." : candidate.approvalReason;
        var source = candidate.source;
        var sourceUrl = PitchToIdeaConverter.BuildSourceUrl(source);
        var sourceTitle = string.IsNullOrWhiteSpace(source?.title) ? "Untitled source" : source.title;
        var sourceLabel = string.IsNullOrWhiteSpace(sourceUrl)
            ? sourceTitle
            : $"[{sourceTitle}]({sourceUrl})";
        var lines = new List<string>();

        lines.Add("Vote thumbs-up to approve this pitch. HBOT will DM you once when its episode premieres. Remove your upvote before approval to withdraw.");
        lines.Add($"**Source**\n{sourceLabel}\n{source?.Summary()}");
        if (!string.IsNullOrWhiteSpace(pitch))
            lines.Add($"**Pitch**\n{pitch}");
        if (!string.IsNullOrWhiteSpace(cast))
            lines.Add($"**Cast**\n{cast}");

        lines.Add($"**Why it passed**\n{reason}");

        return string.Join("\n\n", lines);
    }

    private static string Trim(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        return text.Length <= max ? text : text.Substring(0, max - 3) + "...";
    }

}

public sealed class DiscordMessageRef
{
    public string channelId;
    public string messageId;
}

public static class PitchCandidateFactory
{
    public static PitchCandidate FromText(string text, WebSourceDocument source, string generatorSlug, string discordChannelKey, int expirationMinutes, string approvalReason = null)
    {
        var now = DateTime.UtcNow;
        return new PitchCandidate
        {
            // An event can return after its cooldown with a fresh snapshot and a fresh voting window.
            id = source == null ? Guid.NewGuid().ToString("N") : source.Provider == "reddit" || source.Provider == "discord"
                ? source.Identity : source.Identity + ":" + Guid.NewGuid().ToString("N"),
            source = source,
            body = NormalizeBody(text, source),
            approvalReason = approvalReason,
            status = PitchStatus.Draft,
            discordChannelKey = discordChannelKey,
            createdAtUtc = now.ToString("O"),
            expiresAtUtc = now.AddMinutes(Mathf.Max(1, expirationMinutes)).ToString("O"),
            generatorSlug = generatorSlug
        };
    }

    private static string NormalizeBody(string text, WebSourceDocument source)
    {
        if (!string.IsNullOrWhiteSpace(text))
            return text.Trim();

        return $"Title: {source?.title ?? "Untitled pitch"}\nPitch: No pitch body generated.\nCast: None specified.";
    }
}

public static class PitchCandidateText
{
    public static string GetBody(PitchCandidate candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate?.body))
            return candidate.body.Trim();

        return $"Title: {candidate?.source?.title ?? "Untitled pitch"}\nPitch: No pitch body generated.\nCast: None specified.";
    }

    public static string GetTitle(PitchCandidate candidate)
    {
        var sections = GetBody(candidate).Parse("Title", "Pitch Title");
        foreach (var value in sections.Values)
            if (!string.IsNullOrWhiteSpace(value))
                return FirstLine(value);

        if (!string.IsNullOrWhiteSpace(candidate?.source?.title))
            return candidate.source.title.Trim();

        return FirstLine(GetBody(candidate));
    }

    public static string GetPitch(PitchCandidate candidate)
    {
        var body = GetBody(candidate);
        var value = body.Find("Pitch");
        if (!string.IsNullOrWhiteSpace(value))
            return value;

        var sections = body.Parse("Pitch");
        return sections.TryGetValue("Pitch", out value) ? value : string.Empty;
    }

    public static string GetCast(PitchCandidate candidate)
    {
        var body = GetBody(candidate);
        var value = body.Find("Cast");
        if (!string.IsNullOrWhiteSpace(value))
            return value;

        var sections = body.Parse("Cast");
        return sections.TryGetValue("Cast", out value) ? value : string.Empty;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "Untitled pitch";

        return text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimStart('-', '*').Trim())
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "Untitled pitch";
    }
}

public static class PitchCandidateEvaluator
{
    public static bool IsApproved(string evaluation)
    {
        var verdict = evaluation.Find("Verdict");
        if (string.IsNullOrWhiteSpace(verdict))
            verdict = evaluation.Find("Decision");

        return verdict.IndexOf("approve", StringComparison.OrdinalIgnoreCase) >= 0 ||
            verdict.IndexOf("pass", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static string GetReason(string evaluation)
    {
        var reason = evaluation.Find("Reason");
        if (!string.IsNullOrWhiteSpace(reason))
            return reason;

        var issue = evaluation.Find("Issue");
        if (!string.IsNullOrWhiteSpace(issue))
            return issue;

        return string.IsNullOrWhiteSpace(evaluation) ? "No evaluator reason returned." : PitchCandidateTextPreview(evaluation, 180);
    }

    private static string PitchCandidateTextPreview(string text, int max)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed.Substring(0, max - 3) + "...";
    }
}
