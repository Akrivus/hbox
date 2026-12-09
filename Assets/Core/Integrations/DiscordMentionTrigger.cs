using System;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

public static class DiscordMentionTrigger
{
    public static LiveReactionMessage Parse(JToken payload, string botUserId, DiscordLiveReactionConfigs config, DateTimeOffset now)
    {
        if (config?.Enabled != true || !Numeric(botUserId) || payload == null) return null;
        var channel = (string)payload["channel_id"];
        var guild = (string)payload["guild_id"];
        var id = (string)payload["id"];
        var author = payload["author"];
        var authorId = (string)author?["id"];
        var type = (int?)payload["type"] ?? 0;
        if (!Numeric(channel) || !Numeric(guild) || !Numeric(id) || !Numeric(authorId) ||
            !(config.ChannelIds ?? Array.Empty<string>()).Contains(channel, StringComparer.Ordinal) ||
            authorId == botUserId || (bool?)author?["bot"] == true || payload["webhook_id"] != null ||
            (type != 0 && type != 19)) return null;
        if (!(payload["mentions"] as JArray ?? new JArray()).Any(user => (string)user["id"] == botUserId)) return null;
        var content = (string)payload["content"] ?? "";
        var mention = new Regex(@"<@!?" + Regex.Escape(botUserId) + @">");
        // Explicit textual mention required: a reply's automatic author ping is not a request to the show.
        if (!mention.IsMatch(content)) return null;
        var text = mention.Replace(content, "").Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = Regex.Replace(text, @"<@!?[0-9]+>", "[user mention]");
        text = Regex.Replace(text, @"<@&[0-9]+>", "[role mention]");
        text = Regex.Replace(text, @"<#[0-9]+>", "[channel mention]");
        if (!DateTimeOffset.TryParse((string)payload["timestamp"], out var published)) return null;
        if (published > now.AddSeconds(30) || now - published > TimeSpan.FromSeconds(config.MaxAgeSeconds)) return null;
        return new LiveReactionMessage
        {
            source = "discord", scope = botUserId + ":" + guild, conversationId = channel, id = id,
            authorId = authorId, authorName = LiveReactionInbox.Limit((string)payload["member"]?["nick"] ??
                (string)author?["global_name"] ?? (string)author?["username"] ?? "Discord viewer", 100),
            text = LiveReactionInbox.Limit(text, 4000), publishedAtUtc = published, receivedAtUtc = now
        };
    }
    private static bool Numeric(string value) => Regex.IsMatch(value ?? "", "^[0-9]{5,25}$");
}
