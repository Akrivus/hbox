using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

// Shared playback policy. Source-specific generation stays with its source; all reactions enter here.
public sealed class LiveReactionCoordinator
{
    public const int AudiencePriority = 10;
    public const int SoccerPriority = 100;
    public const string AudienceMarker = "[audience-reaction]";
    public const string SoccerMarker = "[soccer-interrupt]";
    private object audienceGenerationOwner;
    public bool TryBeginAudienceGeneration(object owner)
    {
        if (audienceGenerationOwner != null) return false;
        audienceGenerationOwner = owner; return true;
    }
    public void EndAudienceGeneration(object owner)
    {
        if (ReferenceEquals(audienceGenerationOwner, owner)) audienceGenerationOwner = null;
    }
    private sealed class Source
    {
        public Func<bool> pending;
        public Func<string> context;
        public Func<string> revision;
    }
    private readonly Dictionary<object, Source> soccerSources = new Dictionary<object, Source>();
    private readonly List<(string contextKey, string episode, string text, DateTimeOffset at)> spoken = new List<(string, string, string, DateTimeOffset)>();
    private readonly Dictionary<ChatNode, Action> completions = new Dictionary<ChatNode, Action>();
    private readonly List<Pending> audience = new List<Pending>();
    private readonly List<(string key, string conversation, string response, DateTimeOffset at)> interactions = new List<(string, string, string, DateTimeOffset)>();
    private sealed class Pending
    {
        public Chat chat;
        public IReadOnlyList<ChatNode> nodes;
        public DateTimeOffset expires;
        public Func<bool> valid;
        public Action abandoned;
        public HashSet<ChatNode> played = new HashSet<ChatNode>();
    }
    public void RegisterSoccer(object source, Func<bool> pending, Func<string> context = null, Func<string> revision = null) =>
        soccerSources[source] = new Source { pending = pending, context = context, revision = revision };
    public void UnregisterSoccer(object source) => soccerSources.Remove(source);
    public string WorldContext() => JsonConvert.SerializeObject(soccerSources.Values.Select(s => s.context?.Invoke())
        .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => LiveReactionInbox.Limit(s, 4000)));
    public string WorldRevision() => string.Join("\n", soccerSources.Values.Select(s => s.revision?.Invoke())
        .Where(s => !string.IsNullOrWhiteSpace(s)).OrderBy(s => s, StringComparer.Ordinal));
    public bool CanInject(Chat chat, int priority)
    {
        if (chat?.Nodes == null || chat.RecordedMatchPlayback != null) return false;
        if (priority >= SoccerPriority) return true;
        if (soccerSources.Values.Any(source => source.pending())) return false;
        return !chat.Nodes.Any(n => n != null && n.New && (n.Notes == AudienceMarker || n.Notes == SoccerMarker));
    }
    public bool TryInject(Chat chat, IReadOnlyList<ChatNode> nodes, int priority,
        Func<Chat, IEnumerable<ChatNode>, bool> inject, Action completed = null, DateTimeOffset expires = default,
        Func<bool> valid = null, Action abandoned = null)
    {
        if (nodes == null || nodes.Count == 0 || !CanInject(chat, priority) || !inject(chat, nodes)) return false;
        if (completed != null) completions[nodes.Last()] = completed;
        if (priority == AudiencePriority) audience.Add(new Pending { chat = chat, nodes = nodes,
            expires = expires == default ? DateTimeOffset.MaxValue : expires, valid = valid, abandoned = abandoned });
        return true;
    }
    // Called only after a line finishes successfully, never from a queued or merely activated node.
    public void RecordSpoken(Chat chat, ChatNode node, DateTimeOffset now)
    {
        spoken.Add((chat.ManagerContext.Key, chat.FileName, LiveReactionInbox.Limit(node.Actor?.Name + ": " + node.Say, 500), now));
        spoken.RemoveAll(line => line.at < now.AddMinutes(-30));
        if (spoken.Count > 24) spoken.RemoveRange(0, spoken.Count - 24);
        var packet = audience.FirstOrDefault(p => p.nodes.Contains(node));
        packet?.played.Add(node);
        if (completions.TryGetValue(node, out var complete) && (packet == null || packet.played.Count == packet.nodes.Count))
        {
            completions.Remove(node); complete();
        }
        audience.RemoveAll(p => p.played.Count == p.nodes.Count);
    }
    public string Context(Chat chat, DateTimeOffset now) => JsonConvert.SerializeObject(spoken
        .Where(line => line.contextKey == chat.ManagerContext.Key && line.at >= now.AddMinutes(-30))
        .Select(line => new { dialogue = line.text, episode = line.episode, atUtc = line.at }));
    public void RememberInteraction(string contextKey, string conversation, string response)
    {
        interactions.Add((contextKey, LiveReactionInbox.Limit(conversation, 3000), LiveReactionInbox.Limit(response, 1500), DateTimeOffset.UtcNow));
        if (interactions.Count > 5) interactions.RemoveAt(0);
    }
    public string Interactions(string contextKey) => JsonConvert.SerializeObject(interactions.Where(i => i.key == contextKey && i.at >= DateTimeOffset.UtcNow.AddMinutes(-30))
        .Select(i => new { i.conversation, i.response }));
    // Runs at line boundaries, so an already speaking line is allowed to finish.
    public void Prune(Chat chat, DateTimeOffset now)
    {
        foreach (var pending in audience.Where(p => p.chat == chat && (p.expires <= now || p.valid?.Invoke() == false)).ToArray())
            Abandon(pending);
    }
    private void Abandon(Pending pending)
    {
        foreach (var node in pending.nodes)
        {
            completions.Remove(node);
            if (node.New) { node.ReleaseRuntimeAudio(); pending.chat.Nodes.Remove(node); }
        }
        audience.Remove(pending);
        try { pending.abandoned?.Invoke(); }
        catch (Exception) { /* Reservation is already durable; never replay after a failed status update. */ }
    }
    public void Forget(Chat chat)
    {
        foreach (var pending in audience.Where(p => p.chat == chat).ToArray()) Abandon(pending);
        foreach (var node in chat.Nodes ?? new List<ChatNode>()) completions.Remove(node);
        foreach (var node in (chat.Nodes ?? new List<ChatNode>()).Where(n => n != null && n.Notes == AudienceMarker).ToArray())
        { node.ReleaseRuntimeAudio(); chat.Nodes.Remove(node); }
    }
}
