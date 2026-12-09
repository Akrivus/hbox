using System.Collections.Generic;
using Newtonsoft.Json;

public class DiscordConfigs : IConfig
{
    public string Type => "discord";
    public Dictionary<string, string> WebhookURLs { get; set; }
    public string AvatarURL { get; set; }
    public bool EnableBot { get; set; }
    public string BotToken { get; set; }
    public string GatewayURL { get; set; } = "wss://gateway.discord.gg/?v=10&encoding=json";
    public string ApplicationId { get; set; }
    public string[] SlashCommandGuildIds { get; set; }
    public bool EnableIdeaCommand { get; set; } = true;
    public DiscordLiveReactionConfigs LiveReactions { get; set; }
    public string RecapChannelKey { get; set; } = "polbots";
    // Legacy identity migration only; recaps no longer read Discord message history.
    public string RecapSourceChannelId { get; set; }
    public int RecapCooldownSeconds { get; set; } = 300;
    public int DefaultDailyRecapLimit { get; set; } = 3;
    public int BoosterDailyRecapLimit { get; set; } = 10;
    public int AdminDailyRecapLimit { get; set; } = 30;
    private Dictionary<string, DiscordSubmissionChannelConfigs> submissionChannels;
    private bool submissionChannelsSpecified;
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, DiscordSubmissionChannelConfigs> SubmissionChannels
    {
        get => submissionChannels;
        set { submissionChannels = value; submissionChannelsSpecified = true; }
    }

    // Read legacy configs, but always serialize the canonical name. Explicit canonical
    // values (including empty/null mappings) win regardless of JSON property order.
    [JsonProperty("TipsChannels")]
    private Dictionary<string, DiscordSubmissionChannelConfigs> LegacyTipsChannels
    {
        set { if (!submissionChannelsSpecified) submissionChannels = value; }
    }
    public int DefaultDailyIdeaLimit { get; set; } = 3;
    public int BoosterDailyIdeaLimit { get; set; } = 10;
    public string[] BoosterRoleIds { get; set; }
    public int AdminDailyIdeaLimit { get; set; } = 30;
    public string[] AdminRoleIds { get; set; }
    public string[] AdminUserIds { get; set; }
}
