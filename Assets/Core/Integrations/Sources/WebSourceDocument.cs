using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;

public interface IWebSource
{
    string SourceKey { get; }
    string PromptRoot { get; }
    System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<WebSourceDocument>> FetchBatchAsync(int limit);
    void RememberAccepted(WebSourceDocument source);
}

[Serializable]
public class WebSourceDocument
{
    // Keep the legacy field names so saved Reddit pitches remain readable.
    public string provider = "reddit";
    public string id;
    public string title;
    public string selftext;
    public string author;
    public string subreddit;
    public string permalink;
    public string url;
    public int score;
    public int commentCount;
    public string threadContext;
    public string promptContext;
    public string fetchedAtUtc;
    public string logoUrl;
    public int? brandColor;
    public PolymarketSnapshot market;
    public YouTubeChatClusterMetadata youtubeChat;
    public List<ImageAttachment> images = new List<ImageAttachment>();

    [JsonIgnore] public string Provider => string.IsNullOrWhiteSpace(provider) ? "reddit" : provider;
    [JsonIgnore] public string DisplayName => SourceBrand.Name(Provider);
    [JsonIgnore] public string IdeaSource => Provider == "reddit" ? subreddit ?? "reddit" : Provider;
    [JsonIgnore] public string Identity => Provider + ":" + id;
    [JsonIgnore] public string SourceUrl => !string.IsNullOrWhiteSpace(permalink)
        ? (permalink.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? permalink : "https://reddit.com" + permalink)
        : url ?? string.Empty;

    public string Summary()
    {
        if (Provider == "youtube") return $"YouTube chat cluster | {youtubeChat?.messageIds?.Length ?? 0} messages | {youtubeChat?.startedAtUtc} → {youtubeChat?.endedAtUtc}";
        if (Provider == "discord") return $"Discord submission | Author: {author} | Received: {fetchedAtUtc}";
        if (market == null)
            return $"{subreddit ?? DisplayName} | {Math.Max(0, score):N0} karma | {Math.Max(0, commentCount):N0} comments";
        var outcomes = string.Join(" | ", (market.outcomes ?? Array.Empty<string>()).Select((name, index) =>
            index < (market.prices?.Length ?? 0) ? $"{name}: {market.prices[index].ToString("P1", CultureInfo.InvariantCulture)}" : name));
        return $"{outcomes}\n24h volume: ${market.volume24hr.ToString("N0", CultureInfo.InvariantCulture)} | Liquidity: ${market.liquidity.ToString("N0", CultureInfo.InvariantCulture)}\nSnapshot: {fetchedAtUtc}";
    }

    public string GetGenerationNotes(string channelKey) => VaultPromptTemplate.Read(channelKey,
        "Source Generation/" + (Provider == "youtube" ? "YouTube" : market == null ? "Web" : "Polymarket"));

}

[Serializable]
public sealed class YouTubeChatClusterMetadata
{
    public string videoId;
    public string liveChatId;
    public string[] messageIds;
    public string startedAtUtc;
    public string endedAtUtc;
}

[Serializable]
public sealed class PolymarketSnapshot
{
    public string eventId;
    public string eventTitle;
    public string marketId;
    public string endDate;
    public string resolutionSource;
    public string[] outcomes;
    public double[] prices;
    public double volume24hr;
    public double liquidity;
}

public static class SourceBrand
{
    public static string Name(string key) => key == "youtube" ? "YouTube" : key == "polymarket" ? "Polymarket" : key == "reddit" ? "Reddit" : key == "discord" ? "Discord" : key;
    public static int Color(string key) => key == "youtube" ? 0xFF0000 : key == "reddit" ? 0xFF4500 : key == "discord" ? 0x5865F2 : 0x2E5CFF;
    public static string Logo(string key) => key == "reddit"
        ? "https://www.redditstatic.com/desktop2x/img/favicon/android-icon-192x192.png"
        : key == "youtube" ? "https://www.youtube.com/favicon.ico" : key == "discord" ? "https://discord.com/assets/favicon.ico" : "https://polymarket.com/icons/android-chrome-192x192.png";
}
