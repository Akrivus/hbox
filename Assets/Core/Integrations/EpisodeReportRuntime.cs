using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenAI;
using OpenAI.Chat;
using UnityEngine;

// Captures playback on the main thread; model work runs separately and survives restarts via pending files.
public sealed class EpisodeReportRuntime : MonoBehaviour
{
    private static EpisodeReportRuntime instance;
    private EpisodeReportArchive archive;
    private bool busy;
    private float nextPoll;

    private static EpisodeReportRuntime Instance
    {
        get
        {
            if (instance != null) return instance;
            var host = new GameObject("Episode reports");
            DontDestroyOnLoad(host);
            instance = host.AddComponent<EpisodeReportRuntime>();
            instance.archive = new EpisodeReportArchive(Path.Combine(Application.persistentDataPath, "episode-reports"));
            return instance;
        }
    }

    public static void RegisterChannel(string key)
    {
        try { Instance.archive.EnsureCoverage(key, DateTimeOffset.UtcNow); }
        catch (Exception e) { Debug.LogWarning("Episode report coverage could not be saved: " + e.GetType().Name); }
    }

    public static EpisodePlaybackReport Begin(Chat chat) => new EpisodePlaybackReport(chat);

    public static void Finish(EpisodePlaybackReport capture, bool completed, bool skipped)
    {
        if (capture == null) return;
        try
        {
            capture.Job.CompletedAtUtc = DateTimeOffset.UtcNow;
            var id = Instance.archive.Enqueue(capture.Job, completed, skipped);
            if (id != null) Debug.Log($"Episode report queued: {capture.Job.ChannelKey}/{id}.");
        }
        catch (Exception e) { Debug.LogWarning("Episode report could not be queued: " + e.GetType().Name); }
    }

    private void Update()
    {
        if (busy || !LLM.IsConfigured || DeploymentDrain.IsDraining || Time.unscaledTime < nextPoll) return;
        nextPoll = Time.unscaledTime + 5;
        _ = ProcessNextAsync();
    }

    private async Task ProcessNextAsync()
    {
        busy = true;
        EpisodeReportJob job = null;
        var drainHeld = false;
        try
        {
            job = archive.NextPending(DateTimeOffset.UtcNow);
            if (job == null || !DeploymentDrain.TryBeginGeneration()) return;
            drainHeld = true;
            var summary = await EpisodeReportArchive.SummarizeAsync(job, (instructions, source) =>
                LLM.ChatAsync(null, new List<Message> { new Message(Role.System, instructions), new Message(Role.User, source) }, LlmProfile.Utility));
            archive.Complete(job, summary, DateTimeOffset.UtcNow);
            Debug.Log($"Episode report saved: {job.ChannelKey}/{job.Id} ({summary.Length} characters).");
        }
        catch (Exception e)
        {
            if (job != null)
            {
                try { archive.RetryLater(job, DateTimeOffset.UtcNow); }
                catch (Exception) { Debug.LogWarning("Episode report retry state could not be saved; the source remains queued."); }
            }
            Debug.LogWarning("Episode reporting will retry: " + e.GetType().Name);
        }
        finally
        {
            if (drainHeld) DeploymentDrain.EndGeneration();
            busy = false;
        }
    }
}

public sealed class EpisodePlaybackReport
{
    public EpisodeReportJob Job { get; }
    private readonly HashSet<ChatNode> interrupted = new HashSet<ChatNode>();
    private readonly HashSet<ChatNode> recorded = new HashSet<ChatNode>();

    public EpisodePlaybackReport(Chat chat)
    {
        Job = new EpisodeReportJob
        {
            ChannelKey = chat.Key, ChannelName = chat.ManagerContext?.Name ?? chat.Key,
            EpisodeId = chat.FileName, Title = chat.Title, Location = chat.Location,
            StartedAtUtc = DateTimeOffset.UtcNow, IsReplay = !chat.NewEpisode,
            Cast = (chat.Actors ?? Array.Empty<ActorContext>()).Where(actor => actor?.Reference != null)
                .Select(actor => new EpisodeReportActor { Name = actor.Name, Costume = actor.Costume }).ToList()
        };
    }

    public void Interrupt(ChatNode node) { if (node != null) interrupted.Add(node); }

    public void Played(ChatNode node)
    {
        if (node == null || interrupted.Contains(node) || !recorded.Add(node)) return;
        var speech = node.Say;
        if (string.IsNullOrWhiteSpace(speech) && (node.Actions == null || node.Actions.Length == 0)) return;
        Job.Lines.Add(new EpisodeReportLine { Speaker = node.Actor?.Name ?? "Unknown", Text = speech ?? "", Actions = node.Actions?.ToArray() });
    }
}
