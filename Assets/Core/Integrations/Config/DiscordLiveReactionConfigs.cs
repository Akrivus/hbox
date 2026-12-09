using System;
using System.Linq;
using System.Text.RegularExpressions;

public sealed class DiscordLiveReactionConfigs : LiveReactionOptions
{
    public string[] ChannelIds { get; set; } = Array.Empty<string>();
    public bool EnableScenePitches { get; set; } = true;
    public int ScenePitchMinimumIntervalSeconds { get; set; } = 180;
    public DiscordLiveReactionConfigs() { IdleSeconds = 15; WindowSeconds = 60; }
    public void ValidateDiscord()
    {
        Validate();
        if (Enabled && EnableScenePitches && (ScenePitchMinimumIntervalSeconds < 60 || ScenePitchMinimumIntervalSeconds > 86400))
            throw new ArgumentException("Discord scene pitch interval must be between 60 and 86400 seconds.");
        if (Enabled && (ChannelIds == null || ChannelIds.Length == 0 || ChannelIds.Any(id => !Regex.IsMatch(id ?? "", "^[0-9]{5,25}$"))))
            throw new ArgumentException("Discord live reactions need an explicit list of numeric channel IDs.");
    }
}
