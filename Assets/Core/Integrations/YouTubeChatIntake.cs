using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

// One collector per HBOx server, independent of the currently playing show and any browser window.
public sealed class YouTubeChatIntake : MonoBehaviour
{
    private YouTubeConfigs config = new YouTubeConfigs();
    private YouTubeChatStore store;
    private YouTubeChatClient client;
    private YouTubeChatCollector collector;
    private YouTubeChatClusters clusters;
    private YouTubeLiveReactions reactions;
    private YouTubeTopicReplies topicReplies;
    private YouTubeChatReplyClient replyClient;
    private string replyError;
    private string reactionError;
    private string pitchError;
    private DiscordPremiereState streamState;
    private CancellationTokenSource lifetime;
    private Task collectionTask = Task.CompletedTask;
    private Task deliveryTask = Task.CompletedTask;
    private Task pitchTask = Task.CompletedTask;
    private Task reactionTask = Task.CompletedTask;
    private Task replyTask = Task.CompletedTask;
    private string lastStreamUrl;
    private string configurationError;
    private bool hasYouTubeConfig;
    private bool? configuredHasApiKey;
    private bool configurationLoaded;
    private DateTime nextSnapshot;
    private DateTime nextTick;
    private static object snapshot = new { enabled = false, collectionStatus = "YouTube intake is starting", pendingCount = 0, messages = Array.Empty<YouTubeChatMessage>() };
    public static object Snapshot => Volatile.Read(ref snapshot);

    private void Start()
    {
        try
        {
            streamState = DiscordPremiereState.Open(Path.Combine(Application.persistentDataPath, "hbox-discord-premieres.json"));
            store = new YouTubeChatStore(Path.Combine(Application.persistentDataPath, "youtube-chat"));
            client = new YouTubeChatClient();
            collector = new YouTubeChatCollector(store, client);
            ConfigManager.Reloaded += Reload;
            Reload();
        }
        catch (Exception error)
        {
            configurationError = "YouTube chat archive could not be opened; check its saved files and permissions";
            Debug.LogWarning(configurationError + " (" + error.GetType().Name + ")");
            PublishSnapshot();
        }
    }

    private void Reload()
    {
        var next = new YouTubeConfigs();
        configurationError = null;
        hasYouTubeConfig = false;
        configuredHasApiKey = null;
        try
        {
            var loaded = ConfigManager.LoadConfig<YouTubeConfigs>("hbox.json", "youtube");
            hasYouTubeConfig = loaded != null;
            next = loaded ?? next;
            configuredHasApiKey = !string.IsNullOrWhiteSpace(next.ApiKey);
            next.ValidateChatIntake();
        }
        catch (Exception error)
        {
            // JSON parse errors can quote source text, including credentials. Expose no raw exception message.
            configurationError = error is YouTubeConfigs.ChatConfigurationException ? error.Message
                : "Could not read the shared YouTube configuration";
            Debug.LogWarning(configurationError); next = new YouTubeConfigs();
        }
        if (configurationLoaded && store != null && next.ApiKey != config.ApiKey)
        {
            var cursor = store.Cursor; cursor.nextPollAtUtc = default; store.SetCursor(cursor);
        }
        config = next;
        if (configurationLoaded) collector?.RetryFailedRead();
        configurationLoaded = true;
        if (config.EnableChatPitches && clusters == null)
        {
            try { clusters = new YouTubeChatClusters(Path.Combine(Application.persistentDataPath, "youtube-chat", "clusters")); pitchError = null; }
            catch (Exception) { pitchError = "Cluster archive could not be opened; raw chat collection continues"; }
        }
        if (config.EnableChatReactions && reactions == null)
        {
            try { reactions = new YouTubeLiveReactions(Path.Combine(Application.persistentDataPath, "youtube-chat", "live-reactions.json")); reactionError = null; }
            catch (Exception) { reactionError = "Live reaction receipts could not be opened; raw chat and pitches continue"; }
        }
        if (config.EnableChatTopicReplies)
        {
            try
            {
                config.ValidateTopicReplies();
                if (topicReplies == null)
                {
                    replyClient = replyClient ?? new YouTubeChatReplyClient();
                    topicReplies = new YouTubeTopicReplies(Path.Combine(Application.persistentDataPath, "youtube-chat", "topic-replies.json"), replyClient);
                }
                replyError = null;
            }
            catch (Exception error) { replyError = error is YouTubeConfigs.ChatConfigurationException ? error.Message
                : "Topic reply receipts could not be opened; intake and pitching continue"; }
        }
        topicReplies?.Reset();
        RestartRequests();
        PublishSnapshot();
    }

    private void RestartRequests()
    {
        lifetime?.Cancel(); lifetime?.Dispose(); lifetime = new CancellationTokenSource();
    }

    private void Update()
    {
        if (collector == null || lifetime == null) return;
        var url = streamState.StreamUrl;
        if (lastStreamUrl != url) { lastStreamUrl = url; RestartRequests(); }
        if (DateTime.UtcNow < nextTick) return;
        nextTick = DateTime.UtcNow.AddSeconds(1);
        if (collectionTask.IsCompleted) collectionTask = Observe(() => collector.CollectAsync(config, url, lifetime.Token));
        if (deliveryTask.IsCompleted)
        {
            var settings = config;
            deliveryTask = Observe(() => collector.DeliverAsync(settings,
                (message, channel, token) => DiscordBotService.SendYouTubeChatAsync(message, channel, settings.ChatDiscordWebhookUrl, token), lifetime.Token));
        }
        if (clusters != null && config.EnableChatIntake && config.EnableChatPitches && pitchTask.IsCompleted)
            pitchTask = ProcessClusters(config, lifetime.Token);
        if (reactions != null && config.EnableChatIntake && config.EnableChatReactions && reactionTask.IsCompleted &&
            YouTubeChatClient.TryVideoId(url, out var videoId) && store.Cursor.videoId == videoId)
            reactionTask = reactions.ProcessAsync(AudienceMessages(config), videoId, store.Cursor.liveChatId, config, lifetime.Token);
        if (topicReplies != null && replyTask.IsCompleted && YouTubeChatClient.TryVideoId(url, out var replyVideo) && store.Cursor.videoId == replyVideo)
            replyTask = topicReplies.ProcessAsync(config, replyVideo, store.Cursor.liveChatId, AudienceMessages(config), lifetime.Token, streamState.InviteUrl);
        if (DateTime.UtcNow >= nextSnapshot) { nextSnapshot = DateTime.UtcNow.AddSeconds(1); PublishSnapshot(); }
    }

    private async Task Observe(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            // Stop on a persistence failure rather than repeatedly replaying messages without durable receipts.
            configurationError = "YouTube chat storage failed; collection is stopped until /refresh or restart";
            config = new YouTubeConfigs();
            Debug.LogWarning(configurationError + " (" + error.GetType().Name + ")");
        }
    }

    private async Task ProcessClusters(YouTubeConfigs settings, CancellationToken token)
    {
        try
        {
            clusters.Form(AudienceMessages(settings), settings, DateTimeOffset.UtcNow);
            await clusters.ReviewAsync(settings, DiscordBotService.SubmitYouTubeClusterAsync,
                () => !token.IsCancellationRequested && ReferenceEquals(config, settings), token);
            pitchError = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { pitchError = "Cluster processing failed; saved messages are retained and raw collection continues"; }
    }
    private YouTubeChatMessage[] AudienceMessages(YouTubeConfigs settings) => store.ForClustering()
        .Where(message => !settings.IsChatBotAuthor(message.authorChannelId)).ToArray();

    private void PublishSnapshot()
    {
        var supportedUrl = YouTubeChatClient.TryVideoId(streamState?.StreamUrl, out var configuredVideoId);
        Volatile.Write(ref snapshot, new
        {
            configPath = Path.GetFullPath("hbox.json"),
            configFound = hasYouTubeConfig,
            streamUrlConfigured = !string.IsNullOrWhiteSpace(streamState?.StreamUrl),
            supportedStreamUrl = supportedUrl,
            configuredVideoId,
            lastError = collector?.LastError,
            enabled = config.EnableChatIntake,
            hasApiKey = configuredHasApiKey ?? false,
            apiKeyStatusKnown = configuredHasApiKey.HasValue,
            collectionStatus = configurationError ?? collector?.CollectionStatus ?? "Unavailable",
            deliveryStatus = collector?.DeliveryStatus,
            lastPollAtUtc = collector?.LastPollAtUtc,
            pendingCount = store?.PendingCount ?? 0,
            savedCount = store?.Count ?? 0,
            videoId = store?.Cursor.videoId,
            nextPollAtUtc = store?.Cursor.nextPollAtUtc,
            pitchStatus = !config.EnableChatPitches || !config.EnableChatIntake ? "Cluster pitching disabled" : pitchError ?? clusters?.Status,
            pendingClusters = clusters?.PendingCount ?? 0,
            processedClusters = clusters?.ProcessedCount ?? 0,
            chatOnlyClustersSkipped = clusters?.SkippedCount ?? 0,
            reactionStatus = !config.EnableChatReactions || !config.EnableChatIntake ? "Live audience reactions disabled" : reactionError ?? reactions?.Status,
            performedReactions = reactions?.PlayedCount ?? 0,
            reservedReactions = reactions?.ReservedCount ?? 0,
            reactionOutcome = reactions?.LastOutcome,
            lastReactionAttemptAtUtc = reactions?.LastAttemptAtUtc,
            topicReplyStatus = !config.EnableChatIntake || !config.EnableChatTopicReplies ? "Topic replies disabled" : replyError ?? topicReplies?.Status,
            topicRepliesSent = topicReplies?.SentCount ?? 0,
            messages = (store?.Recent() ?? Array.Empty<YouTubeChatMessage>()).Select(message =>
            {
                var row = JObject.FromObject(message);
                var intent = ChatIntentRouter.Classify(message.text);
                row["intent"] = ChatIntentRouter.Label(message.text);
                row["topicReplyOutcome"] = topicReplies?.Outcome(message) ?? "not replied";
                row["onAirOutcome"] = intent == ChatMessageIntent.Scene ? !config.EnableChatPitches ? "scene pitching disabled" : clusters?.MessageStatus(message) ?? "awaiting scene cluster"
                    : intent == ChatMessageIntent.Ignore ? "ignored" : !config.EnableChatReactions ? "live reactions disabled" : reactions?.Outcome(message) ?? "waiting";
                return row;
            }).ToArray()
        });
    }

    private void OnDestroy()
    {
        ConfigManager.Reloaded -= Reload;
        lifetime?.Cancel(); lifetime?.Dispose(); client?.Dispose(); replyClient?.Dispose();
        Volatile.Write(ref snapshot, new { enabled = false, collectionStatus = "YouTube intake stopped", pendingCount = 0, messages = Array.Empty<YouTubeChatMessage>() });
    }
}
