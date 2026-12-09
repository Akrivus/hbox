using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Utilities.WebSockets;

public partial class DiscordBotService : MonoBehaviour, IConfigurable<DiscordConfigs>
{
    private const int DispatchOpcode = 0;
    private const int HeartbeatOpcode = 1;
    private const int IdentifyOpcode = 2;
    private const int ResumeOpcode = 6;
    private const int ReconnectOpcode = 7;
    private const int InvalidSessionOpcode = 9;
    private const int HelloOpcode = 10;
    private const int HeartbeatAckOpcode = 11;

    private const int InteractionPingType = 1;
    private const int ApplicationCommandType = 2;
    private const int ApplicationCommandAutocompleteType = 4;

    private const int ChannelMessageWithSourceResponseType = 4;
    private const int DeferredChannelMessageWithSourceResponseType = 5;
    private const int ApplicationCommandAutocompleteResultType = 8;

    private const int IntentGuilds = 1 << 0;
    private const int IntentGuildMessageReactions = 1 << 10;
    private const int IntentGuildMessages = 1 << 9;
    private const int IntentMessageContent = 1 << 15;

    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly string ThumbsUpEmoji = char.ConvertFromUtf32(0x1F44D);
    private static readonly string ThumbsDownEmoji = char.ConvertFromUtf32(0x1F44E);

    private bool enableBot;
    private string botToken;
    private string gatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";
    private string applicationId;
    private string[] slashCommandGuildIds = Array.Empty<string>();
    private bool enableIdeaCommand = true;
    private string recapSourceChannelId;
    private string recapChannelKey = "polbots";
    private int recapCooldownSeconds = 300;
    private DiscordRecapService recapService;
    private static readonly SemaphoreSlim recapGate = new SemaphoreSlim(1, 1);
    private static readonly Dictionary<string, HistoryRequestWindow> historyWindows = new Dictionary<string, HistoryRequestWindow>();

    private sealed class HistoryRequestWindow
    {
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        public DateTimeOffset NextRequest;
    }
    private Dictionary<string, DiscordSubmissionChannelConfigs> submissionChannels = new Dictionary<string, DiscordSubmissionChannelConfigs>();
    private static readonly HashSet<DiscordBotService> knownBots = new HashSet<DiscordBotService>();
    private static Dictionary<string, DiscordSubmissionChannelConfigs> allSubmissionChannels = new Dictionary<string, DiscordSubmissionChannelConfigs>();
    private readonly HashSet<string> submissionsInFlight = new HashSet<string>();
    private readonly object submissionsLock = new object();
    private int submissionsRevision;
    private DiscordParticipationPolicy participation = new DiscordParticipationPolicy(null);
    private DiscordReactionVotes reactionVotes;
    private readonly SemaphoreSlim pinLock = new SemaphoreSlim(1, 1);
    private readonly HashSet<string> pitchUnpinsInFlight = new HashSet<string>();
    private readonly Dictionary<string, (int Failures, DateTimeOffset NextAttempt)> unpinRetries = new Dictionary<string, (int, DateTimeOffset)>();
    protected virtual DateTimeOffset UnpinTime => DateTimeOffset.UtcNow;
    private readonly Dictionary<string, (DiscordPostedMessage Message, bool Pitch)> pinnedMessages = new Dictionary<string, (DiscordPostedMessage, bool)>();
    private Task pinCleanup;
    private bool closing;
    private bool quitReady;
    private bool quitRequested;
    private SynchronizationContext unityContext;
    private DiscordPremiereState PremiereState => DiscordPremiereState.Open(Path.Combine(Application.persistentDataPath, "hbox-discord-premieres.json"));

    private CancellationTokenSource lifetimeCts;
    private CancellationTokenSource heartbeatCts;
    private IWebSocket socket;
    private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
    private readonly object usageLock = new object();
    private readonly Dictionary<string, UserIdeaUsage> ideaUsage = new Dictionary<string, UserIdeaUsage>(StringComparer.Ordinal);

    private int? sequence;
    private int heartbeatIntervalMs;
    private bool heartbeatAcknowledged = true;
    private string sessionId;
    private string resumeGatewayUrl;
    private string selfUserId;
    private ConfigManager boundConfigManager;
    private Action<object> configHandler;

    public static DiscordBotService Instance { get; private set; }

    public void Configure(DiscordConfigs config)
    {
        ConfigureLiveReactions(config?.LiveReactions);
        var routes = new Dictionary<string, DiscordSubmissionChannelConfigs>();
        foreach (var pair in config?.SubmissionChannels ?? new Dictionary<string, DiscordSubmissionChannelConfigs>())
        {
            pair.Value?.Validate();
            if (pair.Value?.Enabled == true && !string.IsNullOrWhiteSpace(pair.Key)) routes[pair.Key] = pair.Value;
        }
        ConfigureLiveReactions(config?.LiveReactions);
        submissionChannels = routes;
        knownBots.Add(this);
        RebuildSubmissionRoutes(this);
        enableBot = config?.EnableBot ?? false;
        botToken = config?.BotToken;
        gatewayUrl = string.IsNullOrWhiteSpace(config?.GatewayURL)
            ? "wss://gateway.discord.gg/?v=10&encoding=json"
            : config.GatewayURL;
        applicationId = config?.ApplicationId;
        slashCommandGuildIds = config?.SlashCommandGuildIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? Array.Empty<string>();
        enableIdeaCommand = config?.EnableIdeaCommand ?? true;
        recapSourceChannelId = config?.RecapSourceChannelId;
        recapChannelKey = EpisodeReportArchive.Channel(config?.RecapChannelKey ?? "polbots");
        recapCooldownSeconds = Math.Max(0, config?.RecapCooldownSeconds ?? 300);
        recapService = new DiscordRecapService(Path.Combine(Application.persistentDataPath, "discord-recaps"));
        participation.Configure(config);
        reactionVotes = reactionVotes ?? DiscordReactionVotes.Open(
            Path.Combine(Application.persistentDataPath, "hbox-discord-votes.json"), message => Debug.LogWarning(message));

        if (enableBot && !string.IsNullOrWhiteSpace(botToken))
        {
            StartBot();
            return;
        }

        StopBot();
    }

    private void Start()
    {
        unityContext = SynchronizationContext.Current;
        Instance = this;
        Application.wantsToQuit += WantsToQuit;
        boundConfigManager = (GetComponentInParent<ChatManagerContext>() ?? ChatManagerContext.Current).ConfigManager;
        configHandler = config => Configure((DiscordConfigs)config);
        boundConfigManager.RegisterConfig(typeof(DiscordConfigs), "discord", configHandler, this);
    }

    private void OnDestroy()
    {
        boundConfigManager?.UnregisterConfig("discord", configHandler);
        StopLiveReactions();
        Application.wantsToQuit -= WantsToQuit;
        _ = CleanupPinsAsync();
        knownBots.Remove(this);
        RebuildSubmissionRoutes();
        if (Instance == this)
            Instance = null;

        StopBot();
        sendLock.Dispose();
    }

    private bool WantsToQuit()
    {
        if (quitReady) return true;
        if (!quitRequested)
        {
            quitRequested = true;
            _ = FinishQuitAsync();
        }
        return false;
    }

    private async Task FinishQuitAsync()
    {
        // Let Unity finish dispatching wantsToQuit before requesting quit again.
        await Task.Yield();
        var cleanup = CleanupPinsAsync();
        if (await Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromSeconds(10))) != cleanup)
            Debug.LogWarning("Discord pin cleanup did not finish within the shutdown grace period.");
        quitReady = true;
        Application.Quit();
    }

    private void OnApplicationQuit() => _ = CleanupPinsAsync();

    public Task CleanupPinsAsync()
    {
        closing = true;
        return pinCleanup ?? (pinCleanup = CleanupPinsCoreAsync());
    }

    private async Task CleanupPinsCoreAsync()
    {
        await pinLock.WaitAsync();
        try
        {
            foreach (var pin in pinnedMessages.Values.ToArray())
            {
                if (pin.Pitch && PitchCandidateStore.CanResumeDiscordVote(pin.Message.channel_id, pin.Message.id)) continue;
                await UnpinTrackedMessageAsync(pin.Message);
            }
        }
        finally { pinLock.Release(); }
    }

    public void AddDefaultReplayReactions(DiscordPostedMessage message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.id) || string.IsNullOrWhiteSpace(message.channel_id))
            return;
        if (!enableBot || string.IsNullOrWhiteSpace(botToken))
            return;

        _ = AddDefaultReplayReactionsAsync(message);
    }

    public void AddDefaultPitchReactions(DiscordPostedMessage message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.id) || string.IsNullOrWhiteSpace(message.channel_id))
            return;
        if (!enableBot || string.IsNullOrWhiteSpace(botToken))
            return;

        _ = AddDefaultReplayReactionsAsync(message);
    }

    public void PinPitchMessage(DiscordPostedMessage message, IEnumerable<DiscordMessageRef> previousPitchMessages = null, Func<bool> shouldPin = null)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.id) || string.IsNullOrWhiteSpace(message.channel_id))
            return;
        if (!enableBot || string.IsNullOrWhiteSpace(botToken))
            return;

        _ = PinTrackedMessageAsync(message, true, shouldPin);
    }

    public void PinNowPlayingMessage(DiscordPostedMessage message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.id) || string.IsNullOrWhiteSpace(message.channel_id))
            return;
        if (!enableBot || string.IsNullOrWhiteSpace(botToken))
            return;

        _ = PinNowPlayingMessageAsync(message);
    }

    public void UnpinNowPlayingMessage(DiscordPostedMessage message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.id) || string.IsNullOrWhiteSpace(message.channel_id))
            return;
        if (!enableBot || string.IsNullOrWhiteSpace(botToken))
            return;

        _ = UnpinNowPlayingMessageAsync(message);
    }

    private void StartBot()
    {
        StopBot();
        lifetimeCts = new CancellationTokenSource();
        _ = RunBotLoopAsync(lifetimeCts.Token);
    }

    private void StopBot()
    {
        submissionsRevision++;
        lifetimeCts?.Cancel();
        lifetimeCts?.Dispose();
        lifetimeCts = null;

        StopHeartbeatLoop();

        if (socket != null)
        {
            try
            {
                socket.Close();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"DiscordBotService.StopBot close failed: {e.Message}");
            }

            socket.Dispose();
            socket = null;
        }
    }

    private async Task RunBotLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var activeGatewayUrl = string.IsNullOrWhiteSpace(resumeGatewayUrl) ? gatewayUrl : resumeGatewayUrl;
            WebSocket webSocket = null;

            try
            {
                webSocket = new WebSocket(activeGatewayUrl);
                socket = webSocket;

                webSocket.OnOpen += OnSocketOpened;
                webSocket.OnMessage += OnSocketMessage;
                webSocket.OnError += OnSocketError;
                webSocket.OnClose += OnSocketClosed;

                await webSocket.ConnectAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"DiscordBotService.RunBotLoopAsync failed: {e.Message}");
            }
            finally
            {
                StopHeartbeatLoop();
                if (ReferenceEquals(socket, webSocket))
                    socket = null;
                webSocket?.Dispose();
            }

            if (!cancellationToken.IsCancellationRequested)
                await Task.Delay(ReconnectDelay, cancellationToken);
        }
    }

    private void OnSocketOpened()
    {
        heartbeatAcknowledged = true;
        Debug.Log("Discord bot connected to the gateway.");
    }

    private void OnSocketMessage(DataFrame frame)
    {
        if (frame.Type != OpCode.Text || string.IsNullOrWhiteSpace(frame.Text))
            return;

        _ = HandleGatewayMessageAsync(frame.Text);
    }

    private void OnSocketError(Exception exception)
    {
        if (exception != null)
            Debug.LogWarning($"Discord bot gateway error: {exception.Message}");
    }

    private void OnSocketClosed(CloseStatusCode code, string reason)
    {
        Debug.Log($"Discord bot gateway closed: {(int)code} {reason}");
    }

    private async Task HandleGatewayMessageAsync(string json)
    {
        GatewayPayload payload;

        try
        {
            payload = JsonConvert.DeserializeObject<GatewayPayload>(json);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"Discord bot failed to parse gateway payload: {e.Message}");
            return;
        }

        if (payload == null)
            return;

        if (payload.s.HasValue)
            sequence = payload.s.Value;

        switch (payload.op)
        {
            case DispatchOpcode:
                await HandleDispatchAsync(payload.t, payload.d);
                break;
            case HeartbeatOpcode:
                await SendHeartbeatAsync();
                break;
            case ReconnectOpcode:
                await ReconnectAsync("Discord requested reconnect.");
                break;
            case InvalidSessionOpcode:
                sessionId = null;
                resumeGatewayUrl = null;
                await ReconnectAsync("Discord invalidated the session.");
                break;
            case HelloOpcode:
                heartbeatIntervalMs = payload.d?["heartbeat_interval"]?.Value<int>() ?? 45000;
                StartHeartbeatLoop();
                if (!string.IsNullOrWhiteSpace(sessionId) && sequence.HasValue)
                    await SendResumeAsync();
                else
                    await SendIdentifyAsync();
                break;
            case HeartbeatAckOpcode:
                heartbeatAcknowledged = true;
                break;
        }
    }

    private async Task HandleDispatchAsync(string eventType, JToken payload)
    {
        participation.HandleGuildEvent(eventType, payload);
        switch (eventType)
        {
            case "READY":
                sessionId = payload?["session_id"]?.Value<string>();
                resumeGatewayUrl = payload?["resume_gateway_url"]?.Value<string>();
                selfUserId = payload?["user"]?["id"]?.Value<string>();
                applicationId = payload?["application"]?["id"]?.Value<string>() ?? applicationId ?? selfUserId;
                Debug.Log("Discord bot session is ready.");
                await RegisterSlashCommandsAsync();
                break;
            case "RESUMED":
                await RegisterSlashCommandsAsync();
                break;
            case "MESSAGE_REACTION_ADD":
                HandleReactionEvent(payload, true);
                break;
            case "MESSAGE_REACTION_REMOVE":
                HandleReactionEvent(payload, false);
                break;
            case "INTERACTION_CREATE":
                await HandleInteractionAsync(payload);
                break;
            case "MESSAGE_CREATE":
                if (!QueueLiveMention(payload)) await HandleSubmissionMessageAsync(payload);
                break;
        }
    }

    private static void RebuildSubmissionRoutes(DiscordBotService configuring = null)
    {
        var neededMessageContent = allSubmissionChannels.Count > 0;
        var routes = new Dictionary<string, DiscordSubmissionChannelConfigs>();
        var conflicts = new HashSet<string>();
        foreach (var bot in knownBots)
        foreach (var pair in bot.submissionChannels)
        {
            if (routes.ContainsKey(pair.Key)) conflicts.Add(pair.Key);
            else routes.Add(pair.Key, pair.Value);
        }
        foreach (var channel in conflicts)
        {
            routes.Remove(channel);
            Debug.LogWarning($"Discord submissions channel {channel} has multiple routes; intake disabled until the configuration conflict is fixed.");
        }
        allSubmissionChannels = routes;
        if (neededMessageContent != (routes.Count > 0))
            foreach (var bot in knownBots)
                if (!ReferenceEquals(bot, configuring) && bot.enableBot && !string.IsNullOrWhiteSpace(bot.botToken))
                    bot.StartBot(); // Re-identify when a different show's routes change the required intents.
    }

    private bool IsSubmissionRouteCurrent(string channel, DiscordSubmissionChannelConfigs route) =>
        allSubmissionChannels.TryGetValue(channel, out var current) && ReferenceEquals(current, route);

    private async Task HandleSubmissionMessageAsync(JToken payload)
    {
        var channel = payload?.Value<string>("channel_id");
        if (string.IsNullOrWhiteSpace(channel) || !allSubmissionChannels.TryGetValue(channel, out var route)) return;
        var source = DiscordSubmissionMessage.Parse(payload);
        if (source == null || source.author == selfUserId) return;
        if (route.ImagesContextOnly) foreach (var image in source.images) image.ContextOnly = true;
        lock (submissionsLock) if (!submissionsInFlight.Add(source.Identity)) return;
        var revision = submissionsRevision;
        try
        {
            if (!ServerSource.GetChannelSnapshot().Any(target => string.Equals(target.slug, route.GeneratorSlug, StringComparison.OrdinalIgnoreCase))) return;
            // Cache signed CDN uploads promptly; vision/pitch work runs on Unity's main thread.
            await PrepareSubmissionImagesAsync(source);
            if (revision == submissionsRevision && IsSubmissionRouteCurrent(channel, route))
                QueueDiscordSubmission(source, route, channel, () => revision == submissionsRevision && IsSubmissionRouteCurrent(channel, route));
        }
        catch (Exception e) { Debug.LogWarning("Discord submission intake failed: " + e.Message); }
        finally { lock (submissionsLock) submissionsInFlight.Remove(source.Identity); }
    }

    private int GatewayIntents => IntentGuilds | IntentGuildMessageReactions |
        (allSubmissionChannels.Count == 0 ? (LiveMentionsEnabled ? IntentGuildMessages : 0) : IntentGuildMessages | IntentMessageContent);

    protected virtual Task PrepareSubmissionImagesAsync(WebSourceDocument source) => ImageAttachmentService.PrepareAsync(source.images, null);

    private bool QueueDiscordSubmission(WebSourceDocument source, DiscordSubmissionChannelConfigs route, string channel, Func<bool> isCurrent) =>
        ServerSource.QueueSubmission(route.GeneratorSlug, source, route, isCurrent,
            (candidate, store) => PublishSubmissionPitchAsync(candidate, store, string.IsNullOrWhiteSpace(route.PitchChannelId) ? channel : route.PitchChannelId));

    private DiscordSubmissionChannelConfigs CommandSubmissionRoute(string generatorSlug)
    {
        var routes = allSubmissionChannels.Values.Where(route => string.Equals(route.GeneratorSlug, generatorSlug, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (routes.Length == 0) return new DiscordSubmissionChannelConfigs { GeneratorSlug = generatorSlug };
        if (routes.Select(route => (route.PromptRoot, route.PitchChannelId, route.ImagesContextOnly, route.PitchExpirationMinutes,
            route.PitchMinimumVotesToQueue, route.PitchApprovalScore)).Distinct().Count() != 1)
            throw new ArgumentException("This generator has conflicting submission policies. Give its submission channels consistent review and voting settings before using `/idea`.");
        return routes[0];
    }

    private async Task PublishSubmissionPitchAsync(PitchCandidate candidate, PitchCandidateStore store, string channel)
    {
        var response = await SendRestJsonAsync($"https://discord.com/api/v10/channels/{channel}/messages", "POST", new
        {
            content = "# :new: From " + (candidate.source?.DisplayName ?? "Discord") + "!",
            embeds = new[] { PitchDiscordPublisher.BuildEmbed(candidate) },
            allowed_mentions = new { parse = Array.Empty<string>() }
        });
        var posted = response?.ToObject<DiscordPostedMessage>();
        if (string.IsNullOrWhiteSpace(posted?.id) || string.IsNullOrWhiteSpace(posted.channel_id))
            throw new InvalidDataException("Discord did not return a posted pitch message.");
        var previous = store.GetPostedPitchMessages(posted.channel_id, posted.id);
        candidate.discordBotApplicationId = applicationId;
        candidate.discordMessageId = posted.id;
        candidate.discordChannelId = posted.channel_id;
        candidate.discordPinRemoved = false;
        candidate.status = PitchStatus.PostedForVote;
        store.Save(candidate);
        PinPitchMessage(posted, previous, () => candidate.status == PitchStatus.PostedForVote);
        AddDefaultPitchReactions(posted);
    }

    public static void DeleteBotPitchMessage(PitchCandidate candidate)
    {
        var bot = knownBots.FirstOrDefault(value => value.applicationId == candidate.discordBotApplicationId && !string.IsNullOrWhiteSpace(value.botToken));
        if (bot != null) _ = bot.DeleteBotPitchMessageAsync(candidate);
    }

    public static void UnpinPitchMessage(PitchCandidate candidate)
    {
        if (candidate == null || candidate.discordPinRemoved || string.IsNullOrWhiteSpace(candidate.discordMessageId) ||
            string.IsNullOrWhiteSpace(candidate.discordChannelId)) return;
        var key = $"{candidate.discordChannelId}/{candidate.discordMessageId}";
        var bots = knownBots.Where(value => !string.IsNullOrWhiteSpace(value.botToken) &&
            (string.IsNullOrWhiteSpace(candidate.discordBotApplicationId) || value.applicationId == candidate.discordBotApplicationId));
        // Use the service that pinned the webhook card, so pin/unpin share ordering and credentials.
        var bot = bots.OrderByDescending(value => value.pinnedMessages.ContainsKey(key))
            .ThenByDescending(value => value.enableBot).FirstOrDefault();
        if (bot != null) _ = bot.UnpinPitchMessageAsync(candidate, key);
    }

    private async Task UnpinPitchMessageAsync(PitchCandidate candidate, string key)
    {
        lock (pitchUnpinsInFlight) if (!pitchUnpinsInFlight.Add(key)) return;
        try
        {
            if (await UnpinNowPlayingMessageAsync(new DiscordPostedMessage
            {
                channel_id = candidate.discordChannelId,
                id = candidate.discordMessageId
            })) PitchCandidateStore.ConfirmDiscordUnpin(candidate);
        }
        finally { lock (pitchUnpinsInFlight) pitchUnpinsInFlight.Remove(key); }
    }

    private async Task DeleteBotPitchMessageAsync(PitchCandidate candidate)
    {
        try { await SendRestRequestAsync($"https://discord.com/api/v10/channels/{candidate.discordChannelId}/messages/{candidate.discordMessageId}", "DELETE"); }
        catch (Exception e) { Debug.LogWarning("Discord expired submission poll deletion failed: " + e.Message); }
    }

    private void HandleReactionEvent(JToken payload, bool isAdd)
    {
        var userId = payload?["user_id"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(userId) || payload?["burst"]?.Value<bool>() == true ||
            payload?["type"]?.Value<int>() == 1)
            return;
        if (!string.IsNullOrWhiteSpace(selfUserId) && string.Equals(userId, selfUserId, StringComparison.Ordinal))
            return;

        var messageId = payload?["message_id"]?.Value<string>();
        var channelId = payload?["channel_id"]?.Value<string>();
        var emojiName = payload?["emoji"]?["name"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(channelId))
            return;

        var binding = FolderSource.FindReplayByDiscordMessage(messageId, channelId);
        var voteKind = GetVoteKind(emojiName);
        if (voteKind == ReplayVoteKind.None)
            return;

        var weight = participation.VoteWeight(payload?["guild_id"]?.Value<string>(), userId, payload?["member"]);
        var source = isAdd ? "discord-reaction-add" : "discord-reaction-remove";
        var ledgerChannel = binding == null ? channelId : "replay:" + binding.channelKey;
        var ledgerMessage = binding == null ? messageId : binding.slug;
        if (binding != null) reactionVotes.ImportMessageVotes(channelId, messageId, ledgerChannel, ledgerMessage, userId);
        reactionVotes.Apply(ledgerChannel, ledgerMessage, userId, voteKind.ToString(), isAdd, weight, delta =>
        {
            var upDelta = voteKind == ReplayVoteKind.Up ? delta : 0;
            var downDelta = voteKind == ReplayVoteKind.Down ? delta : 0;
            if (binding != null)
            {
                var updated = FolderSource.ApplyVote(binding.channelKey, binding.slug, upDelta, downDelta, source, messageId);
                if (updated != null)
                    Debug.Log($"Discord replay vote updated: {binding.slug} -> up {updated.upVotes}, down {updated.downVotes}, score {updated.voteScore}");
                return updated != null;
            }
            return PitchCandidateStore.TryApplyVote(messageId, channelId, upDelta, downDelta, source, userId,
                reactionVotes.GetUpvoters(channelId, messageId));
        });
    }

    private ReplayVoteKind GetVoteKind(string emojiName)
    {
        if (string.Equals(emojiName, ThumbsUpEmoji, StringComparison.Ordinal) ||
            string.Equals(emojiName, "+1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(emojiName, "thumbsup", StringComparison.OrdinalIgnoreCase))
            return ReplayVoteKind.Up;

        if (string.Equals(emojiName, ThumbsDownEmoji, StringComparison.Ordinal) ||
            string.Equals(emojiName, "-1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(emojiName, "thumbsdown", StringComparison.OrdinalIgnoreCase))
            return ReplayVoteKind.Down;

        return ReplayVoteKind.None;
    }

    private async Task AddDefaultReplayReactionsAsync(DiscordPostedMessage message)
    {
        try
        {
            await AddReactionAsync(message.channel_id, message.id, ThumbsUpEmoji);
            await AddReactionAsync(message.channel_id, message.id, ThumbsDownEmoji);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"Discord bot failed to add default replay reactions: {e.Message}");
        }
    }

    private Task PinNowPlayingMessageAsync(DiscordPostedMessage message) => PinTrackedMessageAsync(message, false);

    private async Task PinTrackedMessageAsync(DiscordPostedMessage message, bool pitch, Func<bool> shouldPin = null)
    {
        await pinLock.WaitAsync();
        try
        {
            if (closing || shouldPin?.Invoke() == false) return;
            // Track before sending: a failed response can still mean Discord applied the pin.
            pinnedMessages[$"{message.channel_id}/{message.id}"] = (message, pitch);
            await PinMessageAsync(message.channel_id, message.id);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"Discord bot failed to pin message: {e.Message}");
        }
        finally { pinLock.Release(); }
    }

    private async Task<bool> UnpinNowPlayingMessageAsync(DiscordPostedMessage message)
    {
        if (string.IsNullOrWhiteSpace(message?.channel_id) || string.IsNullOrWhiteSpace(message.id)) return false;
        await pinLock.WaitAsync();
        try { return await UnpinTrackedMessageAsync(message); }
        finally { pinLock.Release(); }
    }

    private async Task<bool> UnpinTrackedMessageAsync(DiscordPostedMessage message)
    {
        var key = $"{message.channel_id}/{message.id}";
        unpinRetries.TryGetValue(key, out var retry);
        if (retry.NextAttempt > UnpinTime) return false;
        // Retain failed cleanup requests, including messages restored from an earlier run.
        pinnedMessages[key] = (message, false);
        try
        {
            await UnpinMessageAsync(message.channel_id, message.id);
            pinnedMessages.Remove(key);
            unpinRetries.Remove(key);
            return true;
        }
        catch (WebException e) when ((e.Response as HttpWebResponse)?.StatusCode == HttpStatusCode.NotFound)
        {
            pinnedMessages.Remove(key);
            unpinRetries.Remove(key);
            return true;
        }
        catch (Exception e)
        {
            var serverDelay = e.Data["DiscordRetryAfterSeconds"] is double seconds ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
            var delay = DiscordRestThrottle.CleanupBackoff(retry.Failures + 1, serverDelay);
            unpinRetries[key] = (retry.Failures + 1, UnpinTime + delay);
            Debug.LogWarning($"Discord unpin {message.channel_id}/{message.id} deferred for {delay.TotalSeconds:0.##}s after failure {retry.Failures + 1}: {e.Message}");
            return false;
        }
    }

    private async Task HandleInteractionAsync(JToken payload)
    {
        var type = payload?["type"]?.Value<int>() ?? 0;
        try
        {
            switch (type)
            {
            case InteractionPingType:
                await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new { content = "pong" });
                break;
            case ApplicationCommandAutocompleteType:
                await HandleAutocompleteAsync(payload);
                break;
            case ApplicationCommandType:
                await HandleApplicationCommandAsync(payload);
                break;
            case 3:
                await HandlePrivateVoteComponentAsync(payload);
                break;
            }
        }
        catch (Exception e)
        {
            // This handler is launched by the gateway without an awaiting caller. In particular,
            // the initial ACK happens before the recap's generation error handler is entered.
            // Never include exception messages/URLs: Discord callback URLs contain secrets.
            var http = (e as WebException)?.Response as HttpWebResponse;
            var status = e.Data["DiscordHttpStatus"]?.ToString() ?? (http == null ? "none" : ((int)http.StatusCode).ToString(CultureInfo.InvariantCulture));
            Debug.LogWarning($"Discord interaction {payload?["id"]?.Value<string>() ?? "unknown"} failed: {e.GetType().Name}, HTTP {status}. " +
                "Check whether the recap acknowledgment was sent; no generation should start if that request failed.");
        }
    }

    private async Task HandleAutocompleteAsync(JToken payload)
    {
        var commandName = payload?["data"]?["name"]?.Value<string>();
        if (!string.Equals(commandName, "idea", StringComparison.OrdinalIgnoreCase))
            return;

        var focused = payload?["data"]?["options"]?.FirstOrDefault(option => option?["focused"]?.Value<bool>() == true);
        if (!string.Equals(focused?["name"]?.Value<string>(), "generator", StringComparison.OrdinalIgnoreCase))
            return;

        var query = focused?["value"]?.Value<string>() ?? string.Empty;
        var choices = ServerSource.GetChannelSnapshot()
            .Where(channel => channel.active)
            .Where(channel => string.IsNullOrWhiteSpace(query) ||
                channel.slug.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                channel.name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                channel.context.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(25)
            .Select(channel => new
            {
                name = string.IsNullOrWhiteSpace(channel.context) ? $"{channel.name} ({channel.slug})" : $"{channel.context}: {channel.name} ({channel.slug})",
                value = channel.slug
            })
            .ToArray();

        await RespondToInteractionAsync(payload, ApplicationCommandAutocompleteResultType, new { choices });
    }

    private async Task HandleApplicationCommandAsync(JToken payload)
    {
        var commandName = payload?["data"]?["name"]?.Value<string>();
        if (commandName == "vote" || commandName == "rate")
        {
            await HandleVoteCommandAsync(payload, commandName == "rate");
            return;
        }
        if (commandName == "stream")
        {
            await HandleStreamCommandAsync(payload);
            return;
        }
        if (commandName == "invite")
        {
            await HandleInviteCommandAsync(payload);
            return;
        }
        if (commandName == "refresh")
        {
            await HandleRefreshCommandAsync(payload);
            return;
        }
        if (string.Equals(commandName, "recap", StringComparison.OrdinalIgnoreCase))
        {
            await HandleRecapCommandAsync(payload);
            return;
        }
        if (string.Equals(commandName, "idea", StringComparison.OrdinalIgnoreCase))
        {
            await HandleIdeaCommandAsync(payload);
            return;
        }

        await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new
        {
            content = $"Unknown command `{commandName}`.",
            flags = 64
        });
    }

    private bool IsAdminInteraction(JToken payload)
    {
        var user = payload?["member"]?["user"]?.Value<string>("id") ?? payload?["user"]?.Value<string>("id");
        return !string.IsNullOrWhiteSpace(user) && participation.VoteWeight(payload?.Value<string>("guild_id"), user, payload?["member"]) == 3;
    }

    private Task PrivateReplyAsync(JToken payload, string content) => RespondToInteractionAsync(payload,
        ChannelMessageWithSourceResponseType, new { content, flags = 64, allowed_mentions = new { parse = Array.Empty<string>() } });

    private async Task HandleStreamCommandAsync(JToken payload)
    {
        var value = GetStringOption(payload, "set");
        if (value != null && !IsAdminInteraction(payload))
        {
            await PrivateReplyAsync(payload, "Access denied. Only admins can change the stream URL.");
            return;
        }
        try
        {
            if (value != null) PremiereState.SetStreamUrl(value);
            await PrivateReplyAsync(payload, PremiereState.StreamUrl is string url
                ? (value == null ? "Watch the stream: " : "Stream URL saved: ") + "<" + url + ">"
                : "No stream URL is set. An admin can set one with `/stream set:<url>`.");
        }
        catch (ArgumentException e) { await PrivateReplyAsync(payload, e.Message); }
        catch (Exception e)
        {
            Debug.LogWarning("Discord stream URL could not be loaded or saved: " + e.Message);
            await PrivateReplyAsync(payload, "The stream URL could not be loaded or saved. Check the application logs.");
        }
    }

    private async Task HandleInviteCommandAsync(JToken payload)
    {
        var value = GetStringOption(payload, "set");
        var clear = payload?["data"]?["options"]?.FirstOrDefault(option => option.Value<string>("name") == "clear")?.Value<bool>("value") == true;
        if ((value != null || clear) && !IsAdminInteraction(payload))
        {
            await PrivateReplyAsync(payload, "Access denied. Only admins can change the Discord invite.");
            return;
        }
        if (value != null && clear) { await PrivateReplyAsync(payload, "Use either set or clear, not both."); return; }
        try
        {
            if (value != null || clear) PremiereState.SetInviteUrl(clear ? null : value);
            await PrivateReplyAsync(payload, clear ? "Discord invite cleared; YouTube replies will omit it."
                : PremiereState.InviteUrl is string url ? (value == null ? "Join Discord: " : "Discord invite saved: ") + "<" + url + ">"
                : "No Discord invite is set. An admin can set one with `/invite set:<url>`.");
        }
        catch (ArgumentException error) { await PrivateReplyAsync(payload, error.Message); }
        catch (Exception error)
        {
            Debug.LogWarning("Discord invite could not be loaded or saved: " + error.GetType().Name);
            await PrivateReplyAsync(payload, "The Discord invite could not be loaded or saved. Check the application logs.");
        }
    }

    private async Task HandleRefreshCommandAsync(JToken payload)
    {
        if (!IsAdminInteraction(payload))
        {
            await PrivateReplyAsync(payload, "Access denied. Only admins can refresh configs.");
            return;
        }
        await RespondToInteractionAsync(payload, DeferredChannelMessageWithSourceResponseType, new { flags = 64 });
        string result;
        try { result = $"Reloaded configs for {await ReloadRuntimeConfigsAsync()} loaded contexts. Playback continues."; }
        catch (ConfigManager.ConfigRefreshException error)
        {
            result = "Config refresh completed with errors; unaffected settings and collectors were refreshed. " +
                string.Join("; ", error.Failures.Take(3)) + ". Check the application logs for handler stack traces.";
        }
        catch (Exception e)
        {
            Debug.LogWarning("Discord config refresh failed: " + e.GetType().Name + "\n" + e.StackTrace);
            result = "Config refresh failed; some settings may already have applied. Check the application logs.";
        }
        await RespondIdeaResultAsync(payload, result, true);
    }

    protected virtual Task<int> ReloadRuntimeConfigsAsync()
    {
        if (unityContext == null || SynchronizationContext.Current == unityContext) return Task.FromResult(ConfigManager.ReloadAll());
        var completion = new TaskCompletionSource<int>();
        unityContext.Post(_ =>
        {
            try { completion.SetResult(ConfigManager.ReloadAll()); }
            catch (Exception e) { completion.SetException(e); }
        }, null);
        return completion.Task;
    }

    public async Task NotifyPremiereAsync(Idea idea, string title)
    {
        if (!enableBot || string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(idea?.PremiereApprovalId)) return;
        try
        {
            if (!PremiereState.ClaimPremiere(idea.PremiereApprovalId)) return;
            var url = PremiereState.StreamUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                Debug.LogWarning("Premiere DMs skipped because no stream URL is set. Use /stream set:<url> before the next premiere.");
                return;
            }
            foreach (var user in (idea.PremiereDiscordUserIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct())
            {
                try
                {
                    var channel = await SendRestJsonAsync("https://discord.com/api/v10/users/@me/channels", "POST", new { recipient_id = user });
                    var channelId = channel?.Value<string>("id");
                    if (string.IsNullOrWhiteSpace(channelId)) throw new InvalidDataException("Discord did not return a DM channel.");
                    var heading = string.IsNullOrWhiteSpace(title) ? "An episode you approved" : title.Substring(0, Math.Min(title.Length, 250));
                    await PostJsonAsync($"https://discord.com/api/v10/channels/{channelId}/messages", new
                    {
                        content = $"The pitch you voted for is premiering now: **{heading}**\nWatch: <{url}>",
                        allowed_mentions = new { parse = Array.Empty<string>() }
                    });
                }
                catch (Exception e) { Debug.LogWarning($"Premiere DM for approval {idea.PremiereApprovalId} could not be delivered: {e.Message}"); }
            }
        }
        catch (Exception e) { Debug.LogWarning("Premiere notification state could not be saved; DMs skipped: " + e.Message); }
    }

    private async Task HandleRecapCommandAsync(JToken payload)
    {
        var sourceChannel = recapChannelKey;
        var user = payload["member"]?["user"]?.Value<string>("id") ?? payload["user"]?.Value<string>("id");
        var guild = payload.Value<string>("guild_id");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(guild) ||
            (slashCommandGuildIds.Length > 0 && !slashCommandGuildIds.Contains(guild)))
        {
            await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new
            {
                content = "Use `/recap` in the server containing the configured polbots stream. The bulletin will be visible only to you.", flags = 64
            });
            return;
        }
        // Ack before history retrieval or model work; privacy is set on the initial response.
        await RespondToInteractionAsync(payload, DeferredChannelMessageWithSourceResponseType, new { flags = 64 });
        using var reply = new DiscordRecapReplyWindow(content => RespondRecapResultAsync(payload, content),
            WaitForRecapReplyWindowAsync, () => Debug.LogWarning("Discord recap could not update its long-running reply; a completed result will remain available on the next request."));
        _ = reply.MonitorAsync();
        var gateHeld = false;
        var drainHeld = false;
        var progressFailed = false;
        async Task ReportProgress(string message)
        {
            Debug.Log($"Discord recap interaction {payload.Value<string>("id")}: {message}");
            if (progressFailed) return;
            try { await reply.SendAsync(message); }
            catch (Exception)
            {
                // Progress is best-effort; still attempt the final result if an interim edit fails.
                progressFailed = true;
                Debug.LogWarning("Discord recap progress update failed; the final result will still be attempted.");
            }
        }
        try
        {
            // Discord timestamps/snowflakes use milliseconds; use the same boundary for the next window.
            var requestedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var key = $"{guild}-{sourceChannel}-{user}";
            if (sourceChannel == "polbots" && !string.IsNullOrWhiteSpace(recapSourceChannelId))
                recapService.MigrateIdentity($"{guild}-{recapSourceChannelId}-{user}", key);
            var previous = recapService.Load(key);
            var option = GetStringOption(payload, "since");
            var since = DiscordRecapService.ResolveSince(option, requestedAt, previous);
            var pending = recapService.LoadPending(key);
            // Cached replies need no generation slot, including while another user's recap is running.
            if (pending == null && recapService.TryGetCooldownRecap(key, requestedAt, out var cached))
            {
                await reply.SendAsync(cached, true);
                return;
            }
            if (!await recapGate.WaitAsync(0))
            {
                await reply.SendAsync("A recap is already being prepared. Please try again shortly; collecting its saved result won't use another generation.", true);
                return;
            }
            gateHeld = true;
            pending = recapService.LoadPending(key);
            if (pending != null)
            {
                await DeliverPendingRecapAsync(reply, recapService, key, pending);
                return;
            }
            if (!DeploymentDrain.TryBeginGeneration())
            {
                await reply.SendAsync("HBOx is preparing to restart. Please request a fresh recap after it returns; no generation slot was used.", true);
                return;
            }
            drainHeld = true;
            var dailyLimit = participation.DailyRecapLimit(guild, user, payload["member"]);
            if (!recapService.TryBeginRequest(key, requestedAt, dailyLimit, recapCooldownSeconds, out var rejection, consumeCooldown: false))
            {
                // A concurrent request may have finished between the cache check and taking the gate.
                await reply.SendAsync(recapService.TryGetCooldownRecap(key, requestedAt, out var cachedAfterWait) ? cachedAfterWait : rejection, true);
                return;
            }
            await ReportProgress("Reading local episode reports for your recap...");
            var window = await ReadLocalReportsAsync(sourceChannel, since, requestedAt);
            if (window.PendingReports > 0)
            {
                await reply.SendAsync($"{window.PendingReports} episode report(s) in that window are still being prepared. Try again shortly; no cooldown or generation allowance was used.", true);
                return;
            }
            var coverageNotice = window.CoverageStartedAtUtc.HasValue && window.CoverageStartedAtUtc.Value > since
                ? $"Local episode coverage begins <t:{window.CoverageStartedAtUtc.Value.ToUnixTimeSeconds()}:f>; earlier activity is unavailable."
                : null;
            if (window.Reports.Count == 0)
            {
                await reply.SendAsync("No completed episode reports in that window." +
                    (coverageNotice != null ? " " + coverageNotice : !window.CoverageStartedAtUtc.HasValue ? " Local coverage begins when this channel starts playing on the updated release." : ""), true);
                return;
            }
            var reports = EpisodeReportArchive.RecapText(window);
            var instructions = await File.ReadAllTextAsync(DiscordRecapService.PromptPath);
            instructions += "\nThe source below is local completed-episode reports, not character memory embeds. Use the cast emoji legend. Replays are repeated airings, not new story events. Only describe supplied coverage.";
            var input = DiscordRecapService.BuildInput(reports, since, requestedAt,
                string.IsNullOrWhiteSpace(option) ? previous?.Bulletin : null);
            if (!recapService.TryBeginRequest(key, requestedAt, dailyLimit, recapCooldownSeconds, out rejection) ||
                !recapService.TryReserveGeneration(key, DateTimeOffset.UtcNow, dailyLimit, out rejection))
            {
                await reply.SendAsync(rejection, true);
                return;
            }
            var generated = await GenerateRecapAsync(instructions, input, ReportProgress);
            var bulletin = DiscordRecapService.FormatBulletin(generated, since, requestedAt, coverageNotice);
            // Save the completed work before trying Discord: a failed/expired reply must not lose it.
            recapService.SavePending(key, requestedAt, bulletin);
            await DeliverPendingRecapAsync(reply, recapService, key, new DiscordRecapService.Checkpoint { Through = requestedAt, Bulletin = bulletin });
        }
        catch (ArgumentException e) { await reply.SendAsync(e.Message, true); }
        catch (InvalidOperationException e) { await reply.SendAsync(e.Message, true); }
        catch (Exception)
        {
            // REST exception messages may contain interaction tokens; don't log them.
            Debug.LogWarning("Discord recap failed. Check the local episode archive, Recap prompt and LLM configuration.");
            await reply.SendAsync("Couldn't prepare or deliver your recap. Your checkpoint has not moved. If the bulletin finished, use `/recap` again to collect the saved result without another generation. A model attempt still counts toward your daily limit.", true);
        }
        finally
        {
            if (drainHeld) DeploymentDrain.EndGeneration();
            if (gateHeld) recapGate.Release();
        }
    }

    protected virtual Task WaitForRecapReplyWindowAsync(CancellationToken token) => Task.Delay(TimeSpan.FromMinutes(12), token);

    private static async Task DeliverPendingRecapAsync(DiscordRecapReplyWindow reply, DiscordRecapService service,
        string key, DiscordRecapService.Checkpoint pending)
    {
        if (!await reply.SendAsync(pending.Bulletin, true)) return;
        try { service.CommitPending(key, pending); }
        catch (Exception) { Debug.LogWarning("Discord recap was delivered but its checkpoint could not be committed; the saved result is retained for retry."); }
    }

    protected virtual Task<EpisodeReportWindow> ReadLocalReportsAsync(string channel, DateTimeOffset since, DateTimeOffset through) =>
        new EpisodeReportArchive(Path.Combine(Application.persistentDataPath, "episode-reports")).ReadWindowAsync(channel, since, through);

    protected virtual Task<string> GenerateRecapAsync(string instructions, string reports, Func<string, Task> progress = null) =>
        DiscordRecapGenerator.GenerateAsync(instructions, reports, progress);

    private Task RespondRecapResultAsync(JToken payload, string content)
    {
        var appId = payload.Value<string>("application_id") ?? applicationId;
        var token = payload.Value<string>("token");
        return SendRestRequestAsync($"https://discord.com/api/v10/webhooks/{appId}/{token}/messages/@original", "PATCH",
            new { content, allowed_mentions = new { parse = Array.Empty<string>() } });
    }

    private async Task HandleIdeaCommandAsync(JToken payload)
    {
        if (!enableIdeaCommand)
        {
            await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new
            {
                content = "The `/idea` command is disabled right now.",
                flags = 64
            });
            return;
        }

        var generatorSlug = GetStringOption(payload, "generator");
        var prompt = GetStringOption(payload, "prompt");
        if (string.IsNullOrWhiteSpace(generatorSlug) || string.IsNullOrWhiteSpace(prompt))
        {
            await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new
            {
                content = "Both `generator` and `prompt` are required.",
                flags = 64
            });
            return;
        }

        var userId = payload?["member"]?["user"]?["id"]?.Value<string>() ?? payload?["user"]?["id"]?.Value<string>();
        var limit = participation.DailyIdeaLimit(payload?["guild_id"]?.Value<string>(), userId, payload?["member"]);

        var target = ServerSource.GetChannelSnapshot()
            .FirstOrDefault(channel => string.Equals(channel.slug, generatorSlug, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            await RespondIdeaResultAsync(payload, $"Generator `{generatorSlug}` is not available right now.", false);
            return;
        }

        WebSourceDocument source;
        DiscordSubmissionChannelConfigs route;
        try
        {
            var idea = DiscordIdeaSubmission.FromInteraction(payload, prompt);
            source = DiscordSubmissionMessage.FromInteraction(payload, idea);
            route = CommandSubmissionRoute(target.slug);
            if (route.ImagesContextOnly) foreach (var image in source.images) image.ContextOnly = true;
        }
        catch (ArgumentException e)
        {
            await RespondIdeaResultAsync(payload, e.Message, false);
            return;
        }

        // Reject exhausted users before downloading, then reserve atomically after preparation.
        if (!TryConsumeIdeaQuota(userId, limit, out var used, out var resetAt, consume: false))
        {
            await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new
            {
                content = $"You have used {used}/{limit} idea submissions today. Try again after {resetAt:yyyy-MM-dd HH:mm} local time.",
                flags = 64
            });
            return;
        }

        var revision = submissionsRevision;
        var inheritedPolicy = allSubmissionChannels.Values.Any(current => ReferenceEquals(current, route));
        var channel = payload.Value<string>("channel_id") ?? payload["channel"]?.Value<string>("id");
        if (string.IsNullOrWhiteSpace(route.PitchChannelId) && string.IsNullOrWhiteSpace(channel))
        {
            await RespondIdeaResultAsync(payload, "No channel is available for this submission's pitch vote.", false);
            return;
        }
        bool IsCurrent() => revision == submissionsRevision && enableIdeaCommand && route.Enabled &&
            (inheritedPolicy ? allSubmissionChannels.Values.Any(current => ReferenceEquals(current, route)) :
             !allSubmissionChannels.Values.Any(current => string.Equals(current.GeneratorSlug, target.slug, StringComparison.OrdinalIgnoreCase)));
        var deferred = source.images.Count > 0;
        if (deferred)
        {
            await RespondToInteractionAsync(payload, DeferredChannelMessageWithSourceResponseType, new { flags = 64 });
            try { await PrepareSubmissionImagesAsync(source); }
            catch (Exception)
            {
                await RespondIdeaResultAsync(payload, "The images could not be prepared. Nothing was queued; please try again.", true);
                return;
            }
            if (source.images.Any(image => string.IsNullOrEmpty(image.DataBase64)))
            {
                await RespondIdeaResultAsync(payload, "One or more images could not be downloaded or exceeded the image limits. Nothing was queued; please use PNG/JPEG images up to 20 MB and try again.", true);
                return;
            }
        }

        if (!IsCurrent())
        {
            await RespondIdeaResultAsync(payload, "Submission settings changed while processing. Please try again.", deferred);
            return;
        }

        if (!TryConsumeIdeaQuota(userId, limit, out used, out resetAt))
        {
            await RespondIdeaResultAsync(payload, $"You have used {used}/{limit} idea submissions today. Try again after {resetAt:yyyy-MM-dd HH:mm} local time.", deferred);
            return;
        }

        if (!QueueDiscordSubmission(source, route, channel, IsCurrent))
        {
            RefundIdeaQuota(userId, resetAt);
            await RespondIdeaResultAsync(payload, $"Generator `{generatorSlug}` is not available right now.", deferred);
            return;
        }

        var imageNote = source.images.Count == 0 ? string.Empty : $" Included {source.images.Count} image(s).";
        await RespondIdeaResultAsync(payload, $"Submitted your idea for `{target.slug}` for pitch review. Approved pitches require a vote before generation.{imageNote} Usage: {used}/{limit} today.", deferred);
    }

    private Task RespondIdeaResultAsync(JToken payload, string content, bool deferred)
    {
        if (!deferred)
            return RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, new { content, flags = 64 });
        var appId = payload?["application_id"]?.Value<string>() ?? applicationId;
        var interactionToken = payload?["token"]?.Value<string>();
        return SendRestRequestAsync($"https://discord.com/api/v10/webhooks/{appId}/{interactionToken}/messages/@original", "PATCH", new { content });
    }

    private void RefundIdeaQuota(string userId, DateTimeOffset resetAt)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        lock (usageLock)
            if (ideaUsage.TryGetValue(userId, out var usage) && usage.dayKey == resetAt.AddTicks(-1).ToString("yyyy-MM-dd") && usage.count > 0)
                usage.count--;
    }

    private bool TryConsumeIdeaQuota(string userId, int limit, out int usedAfter, out DateTimeOffset resetAt, bool consume = true)
    {
        var now = DateTimeOffset.Now;
        var dayKey = now.ToString("yyyy-MM-dd");
        resetAt = now.Date.AddDays(1);

        if (string.IsNullOrWhiteSpace(userId))
        {
            usedAfter = 1;
            return true;
        }

        lock (usageLock)
        {
            if (!ideaUsage.TryGetValue(userId, out var usage) || !string.Equals(usage.dayKey, dayKey, StringComparison.Ordinal))
                usage = new UserIdeaUsage { dayKey = dayKey, count = 0 };

            if (usage.count >= limit)
            {
                usedAfter = usage.count;
                return false;
            }

            if (consume)
            {
                usage.count++;
                ideaUsage[userId] = usage;
            }
            usedAfter = usage.count;
            return true;
        }
    }

    private static string GetStringOption(JToken payload, string optionName)
    {
        return payload?["data"]?["options"]?
            .FirstOrDefault(option => string.Equals(option?["name"]?.Value<string>(), optionName, StringComparison.OrdinalIgnoreCase))?["value"]?.Value<string>();
    }

    private async Task RegisterSlashCommandsAsync()
    {
        if (string.IsNullOrWhiteSpace(applicationId) || string.IsNullOrWhiteSpace(botToken))
        {
            Debug.LogWarning("Discord command registration skipped: application ID or bot token is missing.");
            return;
        }

        var commands = BuildSlashCommandsPayload();
        if (slashCommandGuildIds.Length == 0)
        {
            await PutJsonAsync($"https://discord.com/api/v10/applications/{applicationId}/commands", commands);
            Debug.Log($"Discord registered {commands.Length} global command(s); local recap channel: {recapChannelKey}.");
            return;
        }

        foreach (var guildId in slashCommandGuildIds)
        {
            await PutJsonAsync($"https://discord.com/api/v10/applications/{applicationId}/guilds/{guildId}/commands", commands);
            Debug.Log($"Discord registered {commands.Length} command(s) for guild {guildId}; local recap channel: {recapChannelKey}.");
        }
    }

    private object[] BuildSlashCommandsPayload()
    {
        var commands = new List<object>();
        commands.Add(new { name = "vote", description = "Privately browse and vote on open pitches", type = 1 });
        commands.Add(new { name = "rate", description = "Privately browse and rate episodes for replay", type = 1 });
        commands.Add(new
        {
            name = "stream", description = "Get the stream link, or set it as an admin", type = 1,
            options = new object[] { new { type = 3, name = "set", description = "Admin only: the stream URL", required = false, max_length = 1500 } }
        });
        commands.Add(new { name = "refresh", description = "Admin only: reload configs without restarting playback", type = 1 });
        commands.Add(new
        {
            name = "invite", description = "Get the Discord invite, or change it as an admin", type = 1,
            options = new object[] {
                new { type = 3, name = "set", description = "Admin only: Discord invite included in YouTube topic replies", required = false, max_length = 200 },
                new { type = 5, name = "clear", description = "Admin only: remove the invite from YouTube replies", required = false } }
        });
        // Keep discovery consistent across show configs using this application. Missing setup
        // is explained by the command instead of silently removing it from Discord's picker.
        commands.Add(new
            {
                name = "recap", description = "A private, concise polbots bulletin since your last recap", type = 1,
                options = new object[] { new
                {
                    type = 3, name = "since", required = false,
                    description = "Optional: 6h, 2d, or 2026-11-28T09:00:00-07:00. Defaults to your last recap.", max_length = 40
                } }
            });
        if (enableIdeaCommand)
        {
            commands.Add(new
            {
                name = "idea",
                description = "Submit an idea for pitch review",
                type = 1,
                options = new object[]
                {
                    new
                    {
                        type = 3,
                        name = "generator",
                        description = "Which generator should receive the idea",
                        required = true,
                        autocomplete = true
                    },
                    new
                    {
                        type = 3,
                        name = "prompt",
                        description = "The idea or prompt to submit",
                        required = true,
                        max_length = 1000
                    }
                }.Concat(DiscordIdeaSubmission.ImageOptionNames.Select(name => (object)new
                {
                    type = 11,
                    name,
                    description = "Optional PNG/JPEG image context (up to 20 MB)",
                    required = false
                })).Concat(new object[] { new
                {
                    type = 5,
                    name = "context_only",
                    description = "Keep all uploaded images off screen; use them only as idea context",
                    required = false
                } }).ToArray()
            });
        }

        return commands.ToArray();
    }

    private async Task RespondToInteractionAsync(JToken interaction, int responseType, object data)
    {
        var interactionId = interaction?["id"]?.Value<string>();
        var interactionToken = interaction?["token"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(interactionId) || string.IsNullOrWhiteSpace(interactionToken))
            return;

        var recap = string.Equals(interaction?["data"]?["name"]?.Value<string>(), "recap", StringComparison.OrdinalIgnoreCase);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        if (recap) Debug.Log($"Discord recap interaction {interactionId}: sending initial response type {responseType}.");
        await PostJsonAsync(
            $"https://discord.com/api/v10/interactions/{interactionId}/{interactionToken}/callback",
            new
            {
                type = responseType,
                data
            }).ConfigureAwait(false);
        if (recap) Debug.Log($"Discord recap interaction {interactionId}: initial response accepted in {elapsed.ElapsedMilliseconds} ms.");
    }

    private void StartHeartbeatLoop()
    {
        StopHeartbeatLoop();
        heartbeatAcknowledged = true;
        heartbeatCts = new CancellationTokenSource();
        _ = RunHeartbeatLoopAsync(heartbeatCts.Token);
    }

    private void StopHeartbeatLoop()
    {
        heartbeatCts?.Cancel();
        heartbeatCts?.Dispose();
        heartbeatCts = null;
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Mathf.Max(1000, heartbeatIntervalMs), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!heartbeatAcknowledged)
            {
                await ReconnectAsync("Discord heartbeat ack timed out.");
                break;
            }

            heartbeatAcknowledged = false;
            await SendHeartbeatAsync();
        }
    }

    private Task SendHeartbeatAsync()
    {
        return SendPayloadAsync(new GatewayOutgoingPayload
        {
            op = HeartbeatOpcode,
            d = sequence.HasValue ? JToken.FromObject(sequence.Value) : JValue.CreateNull()
        });
    }

    private Task SendIdentifyAsync()
    {
        return SendPayloadAsync(new GatewayOutgoingPayload
        {
            op = IdentifyOpcode,
            d = JToken.FromObject(new
            {
                token = botToken,
                intents = GatewayIntents,
                properties = new
                {
                    os = SystemInfo.operatingSystemFamily.ToString(),
                    browser = "hbox",
                    device = "hbox"
                }
            })
        });
    }

    private Task SendResumeAsync()
    {
        return SendPayloadAsync(new GatewayOutgoingPayload
        {
            op = ResumeOpcode,
            d = JToken.FromObject(new
            {
                token = botToken,
                session_id = sessionId,
                seq = sequence ?? 0
            })
        });
    }

    private async Task SendPayloadAsync(GatewayOutgoingPayload payload)
    {
        if (payload == null || socket == null || socket.State != State.Open)
            return;

        var json = JsonConvert.SerializeObject(payload);

        await sendLock.WaitAsync();
        try
        {
            if (socket != null && socket.State == State.Open)
                await socket.SendAsync(json);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"Discord bot failed to send gateway payload: {e.Message}");
        }
        finally
        {
            sendLock.Release();
        }
    }

    private async Task ReconnectAsync(string reason)
    {
        Debug.Log($"Discord bot reconnecting: {reason}");

        try
        {
            if (socket != null && socket.State == State.Open)
                await socket.CloseAsync();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"Discord bot reconnect close failed: {e.Message}");
        }
    }

    private Task AddReactionAsync(string channelId, string messageId, string emoji)
    {
        var encodedEmoji = Uri.EscapeDataString(emoji);
        return SendRestRequestAsync($"https://discord.com/api/v10/channels/{channelId}/messages/{messageId}/reactions/{encodedEmoji}/@me", "PUT");
    }

    private Task PinMessageAsync(string channelId, string messageId)
    {
        return SendRestRequestAsync($"https://discord.com/api/v10/channels/{channelId}/messages/pins/{messageId}", "PUT");
    }

    private Task UnpinMessageAsync(string channelId, string messageId)
    {
        return SendRestRequestAsync($"https://discord.com/api/v10/channels/{channelId}/messages/pins/{messageId}", "DELETE");
    }

    private Task PostJsonAsync(string url, object payload)
    {
        return SendRestRequestAsync(url, "POST", payload);
    }

    private Task PutJsonAsync(string url, object payload)
    {
        return SendRestRequestAsync(url, "PUT", payload);
    }

    protected virtual Task SendRestRequestAsync(string url, string method, object payload = null) => SendRestJsonAsync(url, method, payload);

    protected virtual Task<JToken> SendRestJsonAsync(string url, string method, object payload = null) =>
        SendRestJsonAsync(url, method, payload, CancellationToken.None);

    protected virtual async Task<JToken> SendRestJsonAsync(string url, string method, object payload, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        HistoryRequestWindow history = null;
        var uri = new Uri(url);
        var throttle = DiscordRestThrottle.ForBot(botToken);
        var segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        var botRequest = !uri.AbsolutePath.StartsWith("/api/v10/interactions/", StringComparison.Ordinal) &&
            !uri.AbsolutePath.StartsWith("/api/v10/webhooks/", StringComparison.Ordinal);
        var pinWindow = segments.Length == 7 && segments[2] == "channels" && segments[4] == "messages" && segments[5] == "pins"
            ? throttle.Pins(segments[3]) : null;
        if (pinWindow != null) await pinWindow.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (method == "GET" && uri.AbsolutePath.StartsWith("/api/v10/channels/", StringComparison.Ordinal) &&
            uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
        {
            // Pagination query parameters share one Discord route/bucket. Serialize reads
            // for the same bot/channel, including reads from another loaded show context.
            var key = botToken + "|" + uri.AbsolutePath;
            lock (historyWindows)
            {
                if (!historyWindows.TryGetValue(key, out history)) historyWindows[key] = history = new HistoryRequestWindow();
            }
            await history.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (true)
                {
                    var allowed = botRequest ? throttle.AllowedAt(pinWindow) : DateTimeOffset.MinValue;
                    if (history != null && history.NextRequest > allowed) allowed = history.NextRequest;
                    var delay = allowed - DateTimeOffset.UtcNow;
                    if (delay <= TimeSpan.Zero) break;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = method;
                request.ContentType = "application/json";
                request.UserAgent = "HBOxDiscordBot/1.0";
                if (!uri.AbsolutePath.StartsWith("/api/v10/webhooks/", StringComparison.Ordinal))
                    request.Headers[HttpRequestHeader.Authorization] = $"Bot {botToken}";
                request.Timeout = 20000;
                request.ReadWriteTimeout = 20000;
                using var cancelRequest = cancellationToken.Register(() => request.Abort());
                try
                {
                    if (payload != null)
                    {
                        var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
                        request.ContentLength = bytes.Length;
                        // Do not wait for a Unity frame between opening and uploading the callback.
                        using var stream = await request.GetRequestStreamAsync().ConfigureAwait(false);
                        await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    }
                    else request.ContentLength = 0;

                    using var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false);
                    throttle.ObservePinHeaders(pinWindow, DateTimeOffset.UtcNow,
                        response.Headers["X-RateLimit-Remaining"], response.Headers["X-RateLimit-Reset-After"]);
                    if (history != null)
                        history.NextRequest = DateTimeOffset.UtcNow + DiscordRecapService.HistoryRequestDelay(
                            response.Headers["X-RateLimit-Remaining"], response.Headers["X-RateLimit-Reset-After"]);
                    using var reader = new StreamReader(response.GetResponseStream());
                    var text = await reader.ReadToEndAsync().ConfigureAwait(false);
                    return string.IsNullOrWhiteSpace(text) ? null : JToken.Parse(text);
                }
                catch (WebException e) when (cancellationToken.IsCancellationRequested)
                {
                    e.Response?.Dispose();
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (WebException e) when (DiscordRateLimit.TryGetRetryDelay(e, out var retryDelay))
                {
                    var global = e.Data["DiscordGlobalRateLimit"] is bool isGlobal && isGlobal;
                    throttle.Pause(pinWindow, DateTimeOffset.UtcNow, retryDelay, global && botRequest);
                    e.Data["DiscordRetryAfterSeconds"] = retryDelay.TotalSeconds;
                    e.Data["DiscordHttpStatus"] = 429;
                    e.Response?.Dispose();
                    if (attempt == maxAttempts) throw;
                    Debug.LogWarning($"Discord REST rate-limited; retrying {method} in {retryDelay.TotalSeconds:0.##}s (attempt {attempt + 1}/{maxAttempts}).");
                    if (history != null) history.NextRequest = DateTimeOffset.UtcNow + retryDelay;
                    else if (pinWindow == null && !(global && botRequest)) await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                }
                catch (WebException e) when (attempt < maxAttempts && (method == "GET" || method == "PATCH") &&
                    (e.Status == WebExceptionStatus.ConnectFailure || e.Status == WebExceptionStatus.ReceiveFailure ||
                     e.Status == WebExceptionStatus.SendFailure || e.Status == WebExceptionStatus.ConnectionClosed ||
                     e.Status == WebExceptionStatus.SecureChannelFailure || e.Status == WebExceptionStatus.Timeout))
                {
                    e.Response?.Dispose();
                    var retryDelay = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                    Debug.LogWarning($"Discord REST connection failed; retrying {method} in {retryDelay.TotalSeconds:0.##}s.");
                    await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                }
                catch (WebException e)
                {
                    if (e.Response is HttpWebResponse failed) e.Data["DiscordHttpStatus"] = (int)failed.StatusCode;
                    e.Response?.Dispose();
                    throw;
                }
            }
            return null;
        }
        finally { history?.Gate.Release(); pinWindow?.Gate.Release(); }
    }

    [Serializable]
    private sealed class GatewayPayload
    {
        public int op;
        public JToken d;
        public int? s;
        public string t;
    }

    [Serializable]
    private sealed class GatewayOutgoingPayload
    {
        public int op;
        public JToken d;
    }

    private sealed class UserIdeaUsage
    {
        public string dayKey;
        public int count;
    }

    private enum ReplayVoteKind
    {
        None = 0,
        Up = 1,
        Down = 2
    }
}
