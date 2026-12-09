using System;

public sealed class LiveReactionMessage
{
    public string source;
    public string scope;
    public string conversationId;
    public string id;
    public string authorId;
    public string authorName;
    public string text;
    public string contextKey;
    public DateTimeOffset publishedAtUtc;
    public DateTimeOffset receivedAtUtc;
    public static LiveReactionMessage FromYouTube(YouTubeChatMessage message) => new LiveReactionMessage
    {
        source = "youtube", scope = message.videoId, conversationId = message.liveChatId, id = message.id,
        authorId = message.authorChannelId, authorName = message.authorName, text = message.text,
        publishedAtUtc = DateTimeOffset.TryParse(message.publishedAt, out var time) && time <= message.receivedAtUtc ? time : message.receivedAtUtc,
        receivedAtUtc = message.receivedAtUtc
    };
}

public class LiveReactionOptions
{
    public bool Enabled { get; set; }
    public int IdleSeconds { get; set; } = 15;
    public int WindowSeconds { get; set; } = 60;
    public int MinimumIntervalSeconds { get; set; } = 60;
    public int MaxAgeSeconds { get; set; } = 600;
    public int MaxMessages { get; set; } = 10;
    public int MaxLines { get; set; } = 4;
    public void Validate()
    {
        if (Enabled && (IdleSeconds < 10 || IdleSeconds > 600 || WindowSeconds < IdleSeconds || WindowSeconds > 900 ||
            MinimumIntervalSeconds < 60 || MinimumIntervalSeconds > 3600 || MaxAgeSeconds < WindowSeconds || MaxAgeSeconds > 3600 ||
            MaxMessages < 1 || MaxMessages > 20 || MaxLines < 1 || MaxLines > 6))
            throw new ArgumentException("Invalid live reaction timing or size limits.");
    }
    public static LiveReactionOptions FromYouTube(YouTubeConfigs config) => new LiveReactionOptions
    {
        Enabled = config.EnableChatIntake && config.EnableChatReactions, IdleSeconds = config.ChatReactionIdleSeconds,
        WindowSeconds = config.ChatReactionWindowSeconds, MinimumIntervalSeconds = config.ChatReactionMinimumIntervalSeconds,
        MaxAgeSeconds = config.ChatReactionMaxAgeSeconds, MaxMessages = config.ChatReactionMaxMessages, MaxLines = config.ChatReactionMaxLines
    };
}
