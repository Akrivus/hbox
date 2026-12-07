using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public partial class DiscordBotService
{
    public static Task<bool> SubmitYouTubeClusterAsync(WebSourceDocument source, YouTubeConfigs config, CancellationToken token)
    {
        var bot = knownBots.FirstOrDefault(value => value.enableBot && !value.closing && !string.IsNullOrWhiteSpace(value.botToken));
        if (bot == null || token.IsCancellationRequested) return Task.FromResult(false);
        // Resolve once before queueing. Scene changes must not redirect in-flight review or its winning idea.
        var generatorSlug = ServerSource.ResolveYouTubePitchGenerator(config.ChatPitchGeneratorSlug);
        if (generatorSlug == null) return Task.FromResult(false);
        var channel = config.ChatPitchDiscordChannelId ?? config.ChatDiscordChannelId;
        var settings = new DiscordSubmissionChannelConfigs
        {
            GeneratorSlug = generatorSlug, PromptRoot = "YouTube Chat", PitchChannelId = channel,
            PitchExpirationMinutes = config.ChatPitchExpirationMinutes, PitchMinimumVotesToQueue = config.ChatPitchMinimumVotesToQueue,
            PitchApprovalScore = config.ChatPitchApprovalScore
        };
        settings.Validate();
        return ServerSource.SubmitForReviewAsync(settings.GeneratorSlug, source, settings,
            () => !token.IsCancellationRequested && bot.enableBot && !bot.closing,
            (candidate, store) => bot.PublishSubmissionPitchAsync(candidate, store, channel), token);
    }

    public static async Task<string> SendYouTubeChatAsync(YouTubeChatMessage message, string channelId, CancellationToken token)
    {
        var bot = knownBots.FirstOrDefault(value => value.enableBot && !value.closing && !string.IsNullOrWhiteSpace(value.botToken));
        if (bot == null) throw new InvalidOperationException("Discord bot is not ready.");
        token.ThrowIfCancellationRequested();
        var response = await bot.SendRestJsonAsync($"https://discord.com/api/v10/channels/{channelId}/messages", "POST", new
        {
            embeds = new[] { new
            {
                title = "YouTube chat · viewer message",
                description = LimitYouTubeText(message.text, 4000),
                url = message.StreamUrl,
                color = 16711680,
                author = new { name = LimitYouTubeText(message.authorName, 200) },
                footer = new { text = "Saved for review · YouTube message " + LimitYouTubeText(message.id, 200) },
                fields = new[] { new { name = "Sent at", value = message.publishedAt ?? message.receivedAtUtc.ToString("O") } }
            } },
            nonce = message.Nonce,
            enforce_nonce = true,
            allowed_mentions = new { parse = Array.Empty<string>() }
        }, token);
        var id = (string)response?["id"];
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("Discord did not return a message receipt.");
        return id;
    }

    private static string LimitYouTubeText(string value, int max) => string.IsNullOrEmpty(value) ? "YouTube viewer"
        : value.Length <= max ? value : value.Substring(0, max - 1) + "…";
}
