using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

public class ChatGenerator : MonoBehaviour
{
    public event Func<Chat, Task> OnChatGenerated;

    public ChatManagerContext ManagerContext => chatManagerContext;

    public bool IsActive { get; private set; }
    public bool IsGenerating { get; private set; }
    public int QueueDepth => ideaQueue.Count;

    [SerializeField]
    private bool isApiAccessible = true;

    [SerializeField]
    private bool save = true;

    [SerializeField]
    private bool autoQueueNewChats = true;

    public string slug => $"{ManagerContext.Key}-{name.Replace(' ', '-').ToLower()}";
    public string href => $"/generate/{slug}";

    private ISubGenerator[] generators => _generators ?? (_generators = GetComponents<ISubGenerator>());
    private ISubGenerator[] _generators;

    private ChatManagerContext chatManagerContext;
    private bool apiRegistered;

    private ConcurrentQueue<Idea> ideaQueue = new ConcurrentQueue<Idea>();

    private void Start()
    {
        ResolveManagerContext();
        TryRegisterApi();
        StartCoroutine(UpdateQueue());
    }

    private void Update()
    {
        TryRegisterApi();
    }

    private void OnDestroy()
    {
        if (apiRegistered)
            ServerSource.Instance?.UnregisterGenerator(this);
        StopAllCoroutines();
    }

    private void ResolveManagerContext()
    {
        if (chatManagerContext != null)
            return;

        chatManagerContext = GetComponentInParent<ChatManagerContext>() ?? ChatManagerContext.Current;
    }

    private void TryRegisterApi()
    {
        if (!isApiAccessible || apiRegistered)
            return;

        ResolveManagerContext();
        if (chatManagerContext == null || ServerSource.Instance == null)
            return;

        ServerSource.Instance.RegisterGenerator(this);
        apiRegistered = true;
    }

    private IEnumerator UpdateQueue()
    {
        IsActive = true;
        do
        {
            var idea = default(Idea);
            yield return new WaitUntilTimer(() => !DeploymentDrain.IsDraining && ideaQueue.TryDequeue(out idea), 120);

            if (idea == null)
                continue;

            yield return GenerateAndPlay(idea).AsCoroutine();
        } while (chatManagerContext != null && chatManagerContext.IsActive);
        IsActive = false;
    }

    public void AddIdeaToQueue(Idea idea)
    {
        ideaQueue.Enqueue(idea);
    }

    public void AddPromptToQueue(string prompt)
    {
        OperatorTelemetry.RecordIdeaReceived(this, prompt);
        AddIdeaToQueue(new Idea(prompt));
    }

    public async Task GenerateAndPlay(Idea idea)
    {
        if (!DeploymentDrain.TryBeginGeneration())
        {
            ideaQueue.Enqueue(idea);
            return;
        }
        IsGenerating = true;
        try
        {
            OperatorTelemetry.RecordGenerationStarted(this, idea);
            var resolver = new PromptResolver(chatManagerContext, name, "Ideas");
            await resolver.SaveOutput(idea.Prompt);
            var chat = await GenerateAndSave(idea);
            if (chat != null && autoQueueNewChats)
                ChatManager.Instance.AddToPlayList(chat);
        }
        finally
        {
            IsGenerating = false;
            DeploymentDrain.EndGeneration();
        }
    }

    private async Task<Chat> GenerateAndSave(Idea idea)
    {
        UiEventBus.Publish(chatManagerContext, $"Generating idea: {idea.Prompt}");
        var chat = new Chat(idea, chatManagerContext);

        try
        {
            var prompt = new PromptResolver(this);
            chat = await Generate(prompt, chat);
            chat.Lock();
            if (save)
                chat.Save();
            UiEventBus.Publish(chatManagerContext, $"Generated new scene: {chat.Title}");
        }
        catch (Exception e)
        {
            OperatorTelemetry.RecordGenerationFailed(this, idea, e);
            Debug.LogError(e);
            return null;
        }
        if (chat != null && chat.IsLocked)
            OperatorTelemetry.RecordGenerationCompleted(chat);
        return chat;
    }

    private async Task<Chat> Generate(PromptResolver prompt, Chat chat)
    {
        await LLM.PrepareImagesAsync(chat);
        var options = "- " + string.Join("\n - ", GetCharacterNames());
        var secrets = string.Join(", ", GetCharacterNames(true));
        var locations = "- " + string.Join("\n - ", GetLocationNames());
        var idea = chat.Idea.Prompt;
        var context = await MemoryBucket.GetContext(chat.ManagerContext, slug, chat.BuildRecallQuery());
        
        foreach (var bucketName in chatManagerContext.SharedMemoryBuckets ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(bucketName)) continue;
            var bucket = await MemoryBucket.Get(chatManagerContext, bucketName);
            var shared = await bucket.GetRelevant(chat.BuildRecallQuery());
            if (!string.IsNullOrWhiteSpace(shared))
                context += $"\n\nShared factual context ({bucketName}):\n{shared}";
        }

        prompt = await prompt.Resolve(context, options, idea, secrets, locations);
        var topic = await LLM.CompleteAsync(prompt, chat, false);

        var characters = topic.Find("Characters");
        if (characters != null)
        {
            chat.Actors = characters.Split(',')
                .Select(n => n.Trim())
                .Select(n => chatManagerContext.ActorsSearch[n])
                .OfType<Actor>()
                .Select(a => new ActorContext(a))
                .ToArray();
            topic = topic.Replace("Characters: " + characters, "");
        }

        var location = topic.Find("Location");
        if (location != null)
        {
            chat.Location = location;
            topic = topic.Replace("Location: " + location, "");
        }

        chat.Topic = topic;
        chat.Context = context;

        var tasks = new List<Task>();

        foreach (var g in generators)
        {
            UiEventBus.Publish(chatManagerContext, $"Running generator: {g.GetType().Name}");
            var p = new PromptResolver(this, g);

            if (g.IsBlocking)
            {
                await Task.WhenAll(tasks);
                tasks.Clear();
                await g.Generate(p, chat);
            }
            else
            {
                tasks.Add(g.Generate(p, chat));
            }
        }

        UiEventBus.Publish(chatManagerContext, "Finalizing generators");
        await Task.WhenAll(tasks);

        if (OnChatGenerated != null)
            foreach (Func<Chat, Task> handler in OnChatGenerated.GetInvocationList())
                await handler(chat);

        return chat;
    }

    public void Receive(string message)
    {
        AddIdeaToQueue(new Idea(message));
    }

    private string[] GetCharacterNames(bool legacy = false)
    {
        return chatManagerContext.Actors
            .Select(a => string.Format("{0} ({1})", a.Name, a.Pronouns.Chomp()))
            .ToArray();
    }

    private string[] GetLocationNames()
    {
        return chatManagerContext.Locations
            .Shuffle()
            .ToArray();
    }
}
