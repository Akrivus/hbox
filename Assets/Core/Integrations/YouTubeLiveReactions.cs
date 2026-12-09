using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// YouTube adapter; dialogue generation, receipts and playback are shared with other audience sources.
public sealed class YouTubeLiveReactions
{
    private readonly AudienceLiveReactions shared;
    public YouTubeLiveReactions(string path) { shared = new AudienceLiveReactions(path); }
    public string Status => shared.Status;
    public string LastOutcome => shared.LastOutcome;
    public DateTimeOffset? LastAttemptAtUtc => shared.LastAttemptAtUtc;
    public int PlayedCount => shared.PlayedCount;
    public int ReservedCount => shared.ReservedCount;
    public string Outcome(YouTubeChatMessage message) => shared.Outcome(LiveReactionMessage.FromYouTube(message));
    public Task ProcessAsync(IReadOnlyList<YouTubeChatMessage> messages, string videoId, string liveChatId,
        YouTubeConfigs config, CancellationToken token) => shared.ProcessAsync(messages.Select(LiveReactionMessage.FromYouTube).ToArray(),
            "youtube", videoId, liveChatId, LiveReactionOptions.FromYouTube(config), token);
    public static List<ChatNode> Parse(string output, ActorContext[] cast, int maxLines) => AudienceLiveReactions.Parse(output, cast, maxLines);
}
