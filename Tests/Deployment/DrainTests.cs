using System;
using System.IO;
using System.Reflection;
using System.Text.Json;

internal static class DrainTests
{
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    static void Call(DeploymentDrain drain, string method) => typeof(DeploymentDrain).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(drain, null);
    static void Main()
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "Temp", "DeploymentTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        UnityEngine.Application.dataPath = Path.Combine(root, "HBOX_Data");
        var request = Path.Combine(root, ".hbox-deploy-request.json");
        var status = Path.Combine(root, ".hbox-deploy-status.json");
        var drain = new DeploymentDrain();
        Call(drain, "Awake");
        Check(DeploymentDrain.TryBeginGeneration(), "First generation starts");
        Check(DeploymentDrain.TryBeginGeneration(), "Overlapping generation starts");
        File.WriteAllText(request, "{\"token\":\"test\",\"quit\":true}");
        Call(drain, "Update");
        Check(DeploymentDrain.IsDraining, "Drain enabled");
        Check(!DeploymentDrain.TryBeginGeneration(), "New work blocked");
        Check(!UnityEngine.Application.quit, "Active work prevents shutdown");
        using (var state = JsonDocument.Parse(File.ReadAllText(status)))
        {
            Check(state.RootElement.GetProperty("active").GetInt32() == 2, "All active work counted");
            Check(!state.RootElement.GetProperty("ready").GetBoolean(), "Not ready while active");
            Check(state.RootElement.GetProperty("token").GetString() == "test", "Status echoes request token");
            Check(state.RootElement.GetProperty("protocolVersion").GetInt32() == 2, "Status identifies the new deployment protocol build");
        }
        DeploymentDrain.EndGeneration();
        UnityEngine.Time.realtimeSinceStartup++;
        Call(drain, "Update");
        Check(!UnityEngine.Application.quit, "Remaining work still prevents shutdown");
        DeploymentDrain.EndGeneration();
        UnityEngine.Time.realtimeSinceStartup++;
        Call(drain, "Update");
        Check(UnityEngine.Application.quit, "Shutdown only after all work finishes");
        File.Delete(request);
        UnityEngine.Time.realtimeSinceStartup++;
        Call(drain, "Update");
        Check(!DeploymentDrain.IsDraining, "Removing request cancels drain");
        Check(DeploymentDrain.TryBeginGeneration(), "Generation resumes on cancellation");
        DeploymentDrain.EndGeneration();
        Console.WriteLine("PASS: drain admission, overlapping work, token, safe shutdown, cancellation");
        EditorTests.Run();
    }
}

namespace UnityEngine
{
    public class MonoBehaviour { protected static void DontDestroyOnLoad(object value) { } }
    public class GameObject { public GameObject(string name) { } public void AddComponent<T>() { } }
    public enum RuntimeInitializeLoadType { BeforeSceneLoad }
    public sealed class RuntimeInitializeOnLoadMethodAttribute : Attribute { public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType value) { } }
    public static class Application { public static string dataPath; public static bool isEditor; public static bool isBatchMode; public static bool quit; public static void Quit() => quit = true; }
    public static class Time { public static float realtimeSinceStartup; }
    public static class Debug
    {
        public static void LogWarning(string value) => Console.WriteLine(value);
        public static void Log(string value) => Console.WriteLine(value);
        public static void LogError(string value) => Console.WriteLine(value);
    }
    public static class JsonUtility
    {
        static readonly JsonSerializerOptions Options = new() { IncludeFields = true };
        public static T FromJson<T>(string value) => JsonSerializer.Deserialize<T>(value, Options);
        public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Options);
    }
}
