using System;
using System.IO;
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
    private string pitchError;
    private DiscordPremiereState streamState;
    private CancellationTokenSource lifetime;
    private Task collectionTask = Task.CompletedTask;
    private Task deliveryTask = Task.CompletedTask;
    private Task pitchTask = Task.CompletedTask;
    private string lastStreamUrl;
    private string configurationError;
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
        try
        {
            next = ConfigManager.LoadConfig<YouTubeConfigs>("hbox.json", "youtube") ?? next;
            next.ValidateChatIntake();
        }
        catch (Exception error)
        {
            // JSON parse errors can quote source text, including credentials. Expose no raw exception message.
            configurationError = error is ArgumentException ? "Invalid YouTube chat settings: check channel IDs, cluster bounds, cadence and voting settings"
                : "Could not read the shared YouTube configuration";
            Debug.LogWarning(configurationError); next = new YouTubeConfigs();
        }
        if (store != null && next.ApiKey != config.ApiKey)
        {
            var cursor = store.Cursor; cursor.nextPollAtUtc = default; store.SetCursor(cursor);
        }
        config = next;
        if (config.EnableChatPitches && clusters == null)
        {
            try { clusters = new YouTubeChatClusters(Path.Combine(Application.persistentDataPath, "youtube-chat", "clusters")); pitchError = null; }
            catch (Exception) { pitchError = "Cluster archive could not be opened; raw chat collection continues"; }
        }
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
        if (deliveryTask.IsCompleted) deliveryTask = Observe(() => collector.DeliverAsync(config, DiscordBotService.SendYouTubeChatAsync, lifetime.Token));
        if (clusters != null && config.EnableChatIntake && config.EnableChatPitches && pitchTask.IsCompleted)
            pitchTask = ProcessClusters(config, lifetime.Token);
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
            clusters.Form(store.ForClustering(), settings, DateTimeOffset.UtcNow);
            await clusters.ReviewAsync(settings, DiscordBotService.SubmitYouTubeClusterAsync,
                () => !token.IsCancellationRequested && ReferenceEquals(config, settings), token);
            pitchError = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { pitchError = "Cluster processing failed; saved messages are retained and raw collection continues"; }
    }

    private void PublishSnapshot()
    {
        Volatile.Write(ref snapshot, new
        {
            enabled = config.EnableChatIntake,
            hasApiKey = !string.IsNullOrWhiteSpace(config.ApiKey),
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
            messages = store?.Recent() ?? Array.Empty<YouTubeChatMessage>()
        });
    }

    private void OnDestroy()
    {
        ConfigManager.Reloaded -= Reload;
        lifetime?.Cancel(); lifetime?.Dispose(); client?.Dispose();
        Volatile.Write(ref snapshot, new { enabled = false, collectionStatus = "YouTube intake stopped", pendingCount = 0, messages = Array.Empty<YouTubeChatMessage>() });
    }
}
