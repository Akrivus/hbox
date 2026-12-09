using System;
using System.Threading;
using System.Threading.Tasks;
namespace UnityEngine
{
    public class MonoBehaviour { }
    public static class Application { public static string persistentDataPath; }
    public static class Debug { public static void LogWarning(string text) { } }
}
public static class ConfigManager
{
    public static event Action Reloaded;
    public static YouTubeConfigs Config;
    public static T LoadConfig<T>(string path, string type) where T : class => Config as T;
    public static void Refresh() => Reloaded?.Invoke();
}
public static class DiscordBotService
{
    public static Task<bool> SubmitYouTubeClusterAsync(WebSourceDocument source, YouTubeConfigs config, CancellationToken token) => Task.FromResult(true);
    public static Task<string> SendYouTubeChatAsync(YouTubeChatMessage message, string channel, CancellationToken token) => Task.FromResult("receipt");
    public static Task<string> SendYouTubeChatAsync(YouTubeChatMessage message, string channel, string webhook, CancellationToken token) => Task.FromResult("receipt");
}
public class ImageAttachment { }
public sealed class YouTubeLiveReactions
{
    public YouTubeLiveReactions(string path) { }
    public string Status => "Waiting";
    public string LastOutcome => null;
    public DateTimeOffset? LastAttemptAtUtc => null;
    public int PlayedCount => 0;
    public int ReservedCount => 0;
    public string Outcome(YouTubeChatMessage message) => "waiting";
    public Task ProcessAsync(System.Collections.Generic.IReadOnlyList<YouTubeChatMessage> messages, string video, string chat,
        YouTubeConfigs config, CancellationToken token) => Task.CompletedTask;
}
