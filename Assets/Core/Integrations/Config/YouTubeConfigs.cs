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
        if (ChatPollIntervalSeconds < 60 || ChatPollIntervalSeconds > 3600)
            throw new System.ArgumentException("YouTube ChatPollIntervalSeconds must be between 60 and 3600.");
        if (EnableChatIntake && !System.Text.RegularExpressions.Regex.IsMatch(ChatDiscordChannelId ?? "", @"^\d{5,25}$"))
            throw new System.ArgumentException("YouTube ChatDiscordChannelId must be the numeric Discord channel ID.");
        if (EnableChatPitches && (string.IsNullOrWhiteSpace(ChatPitchGeneratorSlug) ||
            !System.Text.RegularExpressions.Regex.IsMatch(ChatPitchDiscordChannelId ?? ChatDiscordChannelId ?? "", @"^[0-9]{5,25}$") ||
            ChatClusterIdleSeconds < 60 || ChatClusterIdleSeconds > 3600 || ChatClusterWindowSeconds < ChatClusterIdleSeconds || ChatClusterWindowSeconds > 3600 ||
            ChatClusterMaxMessages < 1 || ChatClusterMaxMessages > 50 || ChatPitchLookbackMinutes < 1 || ChatPitchLookbackMinutes > 1440 ||
            ChatPitchMinimumIntervalSeconds < 60 || ChatPitchMinimumIntervalSeconds > 86400 || ChatPitchExpirationMinutes < 1 ||
            ChatPitchMinimumVotesToQueue < 1 || ChatPitchApprovalScore < 1))
            throw new System.ArgumentException("Invalid YouTube cluster, pitch destination, cadence, or voting settings.");
    }
}
