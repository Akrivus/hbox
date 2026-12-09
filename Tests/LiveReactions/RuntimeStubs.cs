using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
namespace UnityEngine {
    public static class Debug { public static void LogWarning(string text) { } }
    public static class Application { public static string persistentDataPath; }
}
public sealed class Actor { public string Name; }
public sealed class ActorContext { public Actor Reference; public string Name => Reference.Name; public string Prompt = "Character description"; }
public sealed class ChatNode
{
    public Actor Actor; public string Say; public string Notes; public bool New; public bool HasPlayableAudio;
    public ChatNode(Actor actor, string say) { Actor = actor; Say = say; }
    public void SetText(string text) { Say = text; }
    public void ReleaseRuntimeAudio() { HasPlayableAudio = false; }
}
public sealed class Idea { public Idea(string prompt) { } }
public sealed class Chat
{
    public ChatManagerContext ManagerContext; public List<ChatNode> Nodes = new List<ChatNode>(); public object RecordedMatchPlayback;
    public ActorContext[] Actors; public string Location = "Meeting room"; public string FileName = "test"; public string Context;
    public Chat(Idea idea, ChatManagerContext context) { ManagerContext = context; }
}
public sealed class ChatManagerContext
{
    public string Key = "polbots"; public ChatGenerator Generator;
    public T[] GetComponentsInChildren<T>(bool inactive) => Generator == null ? Array.Empty<T>() : new[] { (T)(object)Generator };
}
public sealed class ChatGenerator
{
    public ChatManagerContext ManagerContext; public string name = "Default"; public TextToSpeechGenerator Speech = new TextToSpeechGenerator();
    public T GetComponent<T>() => (T)(object)Speech;
}
public sealed class ChatManager
{
    public static ChatManager Instance; public static bool IsPaused; public static bool SkipToEnd;
    public bool ReadyForAction = true; public Chat NowPlaying; public ChatManagerContext CurrentContext;
    public LiveReactionCoordinator LiveReactions = new LiveReactionCoordinator();
    public bool InjectNodes(Chat chat, IEnumerable<ChatNode> nodes)
    {
        if (chat != NowPlaying) return false;
        foreach (var node in nodes) { node.New = true; chat.Nodes.Add(node); } return true;
    }
}
public sealed class TextToSpeechGenerator
{
    public static Func<ChatNode, Task> OnGenerate;
    public async Task GenerateTextToSpeech(ChatNode node)
    {
        if (OnGenerate != null) await OnGenerate(node); else node.HasPlayableAudio = true;
    }
}
public static class DeploymentDrain
{
    public static bool IsDraining => Draining;
    public static bool Draining; public static int Active;
    public static bool TryBeginGeneration() { if (Draining) return false; Active++; return true; }
    public static void EndGeneration() { Active--; }
}
public sealed class PromptResolver
{
    public static object[] Arguments; public static string Template;
    public static string BasePath = "Vault";
    public string Part, Path, Text;
    public PromptResolver(ChatManagerContext context, params string[] parts) {
        Part = string.Join("/", parts); Path = System.IO.Path.Combine(BasePath, context.Key, "Prompts", Part + ".md"); }
    public Task Resolve(params object[] arguments) { Arguments = arguments; Template = System.IO.File.ReadAllText(Path); Text = Template; return Task.CompletedTask; }
}
public static class LLM
{
    public static bool IsConfigured = true; public static Func<Task<string>> Complete;
    public static Task<string> CompleteAsync(PromptResolver prompt, Chat chat, bool fast) => Complete();
}
