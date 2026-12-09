using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

public partial class DiscordBotService
{
    private const string YouTubeWebhookName = "HBOx YouTube chat";
    private readonly Dictionary<string, string> youtubeChatWebhooks = new Dictionary<string, string>();
    private readonly SemaphoreSlim youtubeChatWebhookGate = new SemaphoreSlim(1, 1);
    public static Task<bool> SubmitYouTubeClusterAsync(WebSourceDocument source, YouTubeConfigs config, CancellationToken token)
    {
        var bot = knownBots.FirstOrDefault(value => value.enableBot && !value.closing && !string.IsNullOrWhiteSpace(value.botToken));
        if (bot == null || token.IsCancellationRequested) return Task.FromResult(false);
        // Resolve once before queueing. Scene changes must not redirect in-flight review or its winning idea.
        var generatorSlug = ServerSource.ResolveYouTubePitchGenerator(config.ChatPitchGeneratorSlug);
        if (generatorSlug == null) return Task.FromResult(false);
        // No override means the generator's normal context-aware webhook publisher. Raw chat relay
        // destinations are independent of where full-scene pitches are reviewed.
        var channel = string.IsNullOrWhiteSpace(config.ChatPitchDiscordChannelId) ? null : config.ChatPitchDiscordChannelId.Trim();
        var settings = new DiscordSubmissionChannelConfigs
        {
            GeneratorSlug = generatorSlug, PromptRoot = "YouTube Chat", PitchChannelId = channel,
            PitchExpirationMinutes = config.ChatPitchExpirationMinutes, PitchMinimumVotesToQueue = config.ChatPitchMinimumVotesToQueue,
            PitchApprovalScore = config.ChatPitchApprovalScore
        };
        settings.Validate();
        Func<PitchCandidate, PitchCandidateStore, Task> publish = channel == null ? null :
            (candidate, store) => bot.PublishSubmissionPitchAsync(candidate, store, channel);
        return ServerSource.SubmitForReviewAsync(settings.GeneratorSlug, source, settings,
            () => !token.IsCancellationRequested && bot.enableBot && !bot.closing,
            publish, token);
    }

    public static Task<string> SendYouTubeChatAsync(YouTubeChatMessage message, string channelId, CancellationToken token) =>
        SendYouTubeChatAsync(message, channelId, null, token);

    public static async Task<string> SendYouTubeChatAsync(YouTubeChatMessage message, string channelId, string webhookUrl, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(message?.text)) throw new InvalidDataException("YouTube chat message has no body text.");
        var bot = knownBots.FirstOrDefault(value => value.enableBot && !value.closing && !string.IsNullOrWhiteSpace(value.botToken));
        if (bot == null) throw new InvalidOperationException("Discord bot is not ready.");
        token.ThrowIfCancellationRequested();
        var endpoint = await bot.ResolveYouTubeWebhookAsync(channelId, webhookUrl, token);
        var displayName = (message.authorName ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (displayName.StartsWith("@", StringComparison.Ordinal)) displayName = displayName.Substring(1).TrimStart();
        var username = LimitYouTubeText(displayName, 80);
        if (string.IsNullOrWhiteSpace(username) || username.IndexOf("discord", StringComparison.OrdinalIgnoreCase) >= 0 ||
            username.IndexOf("clyde", StringComparison.OrdinalIgnoreCase) >= 0) username = "YouTube viewer";
        var payload = new JObject
        {
            ["username"] = username,
            ["content"] = LimitYouTubeText(message.text, 2000),
            ["flags"] = 4, // Suppress automatic link embeds as well as explicit embed cards.
            ["allowed_mentions"] = new JObject { ["parse"] = new JArray() }
        };
        if (Uri.TryCreate(message.authorProfileImageUrl, UriKind.Absolute, out var avatar) && avatar.Scheme == "https" && string.IsNullOrEmpty(avatar.UserInfo))
            payload["avatar_url"] = avatar.AbsoluteUri;
        JToken response;
        try { response = await bot.SendRestJsonAsync(endpoint + "?wait=true", "POST", payload, token); }
        catch (Exception error)
        {
            if (error.Data["DiscordHttpStatus"] is int status && (status == 401 || status == 404))
            {
                await bot.youtubeChatWebhookGate.WaitAsync(token);
                try { bot.youtubeChatWebhooks.Clear(); } // Re-discover/recreate a deleted automatic webhook on retry.
                finally { bot.youtubeChatWebhookGate.Release(); }
            }
            throw;
        }
        var id = (string)response?["id"];
        if (string.IsNullOrWhiteSpace(id) || (string)response?["channel_id"] != channelId)
            throw new InvalidDataException("Discord did not return a matching webhook message receipt.");
        return id;
    }

    private async Task<string> ResolveYouTubeWebhookAsync(string channelId, string configuredUrl, CancellationToken token)
    {
        var explicitUrl = !string.IsNullOrWhiteSpace(configuredUrl);
        string endpoint = null;
        if (explicitUrl && !YouTubeConfigs.TryWebhookUrl(configuredUrl, out endpoint))
            throw new ArgumentException("Invalid YouTube chat webhook URL.");
        var key = channelId + ":" + (explicitUrl ? YouTubeChatStore.Identity(endpoint) : "auto");
        await youtubeChatWebhookGate.WaitAsync(token);
        try
        {
            if (youtubeChatWebhooks.TryGetValue(key, out var cached)) return cached;
            if (explicitUrl)
            {
                var webhook = await SendRestJsonAsync(endpoint, "GET", null, token);
                if ((string)webhook?["channel_id"] != channelId)
                    throw new InvalidDataException("YouTube webhook must belong to ChatDiscordChannelId.");
            }
            else
            {
                var webhooks = await SendRestJsonAsync($"https://discord.com/api/v10/channels/{channelId}/webhooks", "GET", null, token);
                if (!(webhooks is JArray array)) throw new InvalidDataException("Discord did not return a webhook list.");
                var hook = array.FirstOrDefault(item => (int?)item["type"] == 1 && (string)item["name"] == YouTubeWebhookName &&
                    !string.IsNullOrEmpty((string)item["token"]));
                if (hook == null)
                    hook = await SendRestJsonAsync($"https://discord.com/api/v10/channels/{channelId}/webhooks", "POST", new { name = YouTubeWebhookName }, token);
                var proposed = "https://discord.com/api/v10/webhooks/" + (string)hook?["id"] + "/" + (string)hook?["token"];
                if ((string)hook?["channel_id"] != channelId || !YouTubeConfigs.TryWebhookUrl(proposed, out endpoint))
                    throw new InvalidDataException("Discord did not return a usable webhook in the configured channel.");
            }
            youtubeChatWebhooks[key] = endpoint; return endpoint;
        }
        finally { youtubeChatWebhookGate.Release(); }
    }

    private static string LimitYouTubeText(string value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "YouTube viewer";
        if (value.Length <= max) return value;
        var end = max - 1;
        if (char.IsHighSurrogate(value[end - 1])) end--;
        return value.Substring(0, end) + "…";
    }
}
