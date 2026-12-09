public class YouTubeConfigs : IConfig
{
    public string Type => "youtube";
    public string AccessToken { get; set; }
    public string RefreshToken { get; set; }
    public string[] Tags { get; set; }
    // Chat intake is machine-wide, configured in hbox.json. Upload fields above remain compatible.
    public bool EnableChatIntake { get; set; }
    public string ApiKey { get; set; }
    public string ChatDiscordChannelId { get; set; }
    public string ChatDiscordWebhookUrl { get; set; }
    public bool EnableChatTopicReplies { get; set; }
    public string ChatReplyOAuthCredentialsPath { get; set; } = "youtube-chat-oauth.json";
    public string ChatReplyChannelId { get; set; }
    public int ChatReplyMinimumIntervalSeconds { get; set; } = 30;
    public int ChatReplyMaxAgeSeconds { get; set; } = 300;
    public int ChatReplyDailyLimit { get; set; } = 25;
    public bool IsChatBotAuthor(string channelId) => !string.IsNullOrWhiteSpace(ChatReplyChannelId) && channelId == ChatReplyChannelId;
    public void ValidateTopicReplies()
    {
        Require(!string.IsNullOrWhiteSpace(ChatReplyOAuthCredentialsPath), nameof(ChatReplyOAuthCredentialsPath), "must identify an authorized-user OAuth file");
        Require(System.Text.RegularExpressions.Regex.IsMatch(ChatReplyChannelId ?? "", "^UC[A-Za-z0-9_-]{22}$"), nameof(ChatReplyChannelId), "must identify the HBOX YouTube channel");
        Require(ChatReplyMinimumIntervalSeconds >= 10 && ChatReplyMinimumIntervalSeconds <= 3600, nameof(ChatReplyMinimumIntervalSeconds), "must be between 10 and 3600 seconds");
        Require(ChatReplyMaxAgeSeconds >= 30 && ChatReplyMaxAgeSeconds <= 3600, nameof(ChatReplyMaxAgeSeconds), "must be between 30 and 3600 seconds");
        Require(ChatReplyDailyLimit >= 1 && ChatReplyDailyLimit <= 1000, nameof(ChatReplyDailyLimit), "must be between 1 and 1000 attempts");
    }
    public int ChatPollIntervalSeconds { get; set; } = 60;
    public bool EnableChatPitches { get; set; }
    public string ChatPitchGeneratorSlug { get; set; } = "default";
    public string ChatPitchDiscordChannelId { get; set; }
    public int ChatClusterIdleSeconds { get; set; } = 120;
    public int ChatClusterWindowSeconds { get; set; } = 600;
    public int ChatClusterMaxMessages { get; set; } = 20;
    public int ChatPitchLookbackMinutes { get; set; } = 60;
    public int ChatPitchMinimumIntervalSeconds { get; set; } = 600;
    public int ChatPitchExpirationMinutes { get; set; } = 180;
    public int ChatPitchMinimumVotesToQueue { get; set; } = 1;
    public int ChatPitchApprovalScore { get; set; } = 1;
    public bool EnableChatReactions { get; set; }
    public int ChatReactionIdleSeconds { get; set; } = 15;
    public int ChatReactionWindowSeconds { get; set; } = 60;
    public int ChatReactionMinimumIntervalSeconds { get; set; } = 60;
    public int ChatReactionMaxAgeSeconds { get; set; } = 600;
    public int ChatReactionMaxMessages { get; set; } = 10;
    public int ChatReactionMaxLines { get; set; } = 4;

    // Resolve against registered generators, not every warmed/preloaded scene.
    public static string ResolveGeneratorSlug(string requested, string currentContextKey, System.Collections.Generic.IEnumerable<string> registeredSlugs)
    {
        var target = requested?.Trim();
        if (string.IsNullOrEmpty(target)) return null;
        if (string.Equals(target, "default", System.StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(currentContextKey)) return null;
            target = currentContextKey + "-default";
        }
        foreach (var slug in registeredSlugs)
            if (string.Equals(slug, target, System.StringComparison.OrdinalIgnoreCase)) return slug;
        return null;
    }

    public void ValidateChatIntake()
    {
        if (EnableChatReactions)
        {
            Require(ChatReactionIdleSeconds >= 10 && ChatReactionIdleSeconds <= 600, nameof(ChatReactionIdleSeconds), "must be between 10 and 600 seconds");
            Require(ChatReactionWindowSeconds >= ChatReactionIdleSeconds && ChatReactionWindowSeconds <= 900, nameof(ChatReactionWindowSeconds), "must be at least ChatReactionIdleSeconds and at most 900 seconds");
            Require(ChatReactionMinimumIntervalSeconds >= 60 && ChatReactionMinimumIntervalSeconds <= 3600, nameof(ChatReactionMinimumIntervalSeconds), "must be between 60 and 3600 seconds");
            Require(ChatReactionMaxAgeSeconds >= ChatReactionWindowSeconds && ChatReactionMaxAgeSeconds <= 3600, nameof(ChatReactionMaxAgeSeconds), "must be at least ChatReactionWindowSeconds and at most 3600 seconds");
            Require(ChatReactionMaxMessages >= 1 && ChatReactionMaxMessages <= 20, nameof(ChatReactionMaxMessages), "must be between 1 and 20");
            Require(ChatReactionMaxLines >= 1 && ChatReactionMaxLines <= 6, nameof(ChatReactionMaxLines), "must be between 1 and 6");
        }
        Require(ChatPollIntervalSeconds >= 60 && ChatPollIntervalSeconds <= 3600, nameof(ChatPollIntervalSeconds), "must be between 60 and 3600 seconds");
        if (EnableChatIntake)
            Require(System.Text.RegularExpressions.Regex.IsMatch(ChatDiscordChannelId ?? "", @"^[0-9]{5,25}$"), nameof(ChatDiscordChannelId), "must be a numeric Discord channel ID");
        if (!string.IsNullOrWhiteSpace(ChatDiscordWebhookUrl))
            Require(TryWebhookUrl(ChatDiscordWebhookUrl, out _), nameof(ChatDiscordWebhookUrl), "must be an HTTPS Discord incoming webhook URL");
        if (EnableChatPitches)
        {
            Require(!string.IsNullOrWhiteSpace(ChatPitchGeneratorSlug), nameof(ChatPitchGeneratorSlug), "must identify a generator, for example default");
            if (!string.IsNullOrWhiteSpace(ChatPitchDiscordChannelId))
                Require(System.Text.RegularExpressions.Regex.IsMatch(ChatPitchDiscordChannelId.Trim(), @"^[0-9]{5,25}$"), nameof(ChatPitchDiscordChannelId), "must be a numeric channel ID, or omitted to use the generator's normal webhook channel");
            Require(ChatClusterIdleSeconds >= 10 && ChatClusterIdleSeconds <= 3600, nameof(ChatClusterIdleSeconds), "must be between 10 and 3600 seconds");
            Require(ChatClusterWindowSeconds >= ChatClusterIdleSeconds && ChatClusterWindowSeconds <= 3600, nameof(ChatClusterWindowSeconds), "must be at least ChatClusterIdleSeconds and at most 3600 seconds");
            Require(ChatClusterMaxMessages >= 1 && ChatClusterMaxMessages <= 50, nameof(ChatClusterMaxMessages), "must be between 1 and 50");
            Require(ChatPitchLookbackMinutes >= 1 && ChatPitchLookbackMinutes <= 1440, nameof(ChatPitchLookbackMinutes), "must be between 1 and 1440 minutes");
            Require(ChatPitchMinimumIntervalSeconds >= 60 && ChatPitchMinimumIntervalSeconds <= 86400, nameof(ChatPitchMinimumIntervalSeconds), "must be between 60 and 86400 seconds");
            Require(ChatPitchExpirationMinutes >= 1, nameof(ChatPitchExpirationMinutes), "must be at least 1 minute");
            Require(ChatPitchMinimumVotesToQueue >= 1, nameof(ChatPitchMinimumVotesToQueue), "must be at least 1");
            Require(ChatPitchApprovalScore >= 1, nameof(ChatPitchApprovalScore), "must be at least 1");
        }
    }

    private static void Require(bool valid, string field, string rule)
    {
        if (!valid) throw new ChatConfigurationException("Invalid YouTube chat setting " + field + ": " + rule + ".");
    }
    // Only fixed, application-authored validation messages are safe to expose. Never expose raw JSON errors.
    public sealed class ChatConfigurationException : System.ArgumentException
    {
        public ChatConfigurationException(string safeMessage) : base(safeMessage) { }
    }

    public static bool TryWebhookUrl(string value, out string canonical)
    {
        canonical = null;
        if (!System.Uri.TryCreate(value?.Trim(), System.UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            (uri.Host != "discord.com" && uri.Host != "discordapp.com")) return false;
        var match = System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath, @"^/api/(?:v[0-9]+/)?webhooks/([0-9]{5,25})/([A-Za-z0-9_-]+)/*$");
        if (!match.Success) return false;
        canonical = "https://discord.com/api/v10/webhooks/" + match.Groups[1].Value + "/" + match.Groups[2].Value;
        return true;
    }
}
