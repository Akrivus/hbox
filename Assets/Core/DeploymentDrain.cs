using System;
using System.IO;
using UnityEngine;

// Local file handshake: no remote shutdown endpoint or extra listening service.
public sealed class DeploymentDrain : MonoBehaviour
{
    public const int ProtocolVersion = 2;
    public static bool IsDraining { get; private set; }
    public static int ActiveGenerations { get; private set; }
    private string requestPath;
    private string statusPath;
    private float nextPoll;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Initialize()
    {
        IsDraining = false;
        ActiveGenerations = 0;
        if (Application.isEditor) return;
        var host = new GameObject("Deployment drain");
        DontDestroyOnLoad(host);
        host.AddComponent<DeploymentDrain>();
    }

    // Called on Unity's main thread, before the first await in generation.
    public static bool TryBeginGeneration()
    {
        if (IsDraining) return false;
        ActiveGenerations++;
        return true;
    }

    public static void EndGeneration() => ActiveGenerations--;

    private void Awake()
    {
        var root = Path.GetDirectoryName(Application.dataPath);
        requestPath = Path.Combine(root, ".hbox-deploy-request.json");
        statusPath = Path.Combine(root, ".hbox-deploy-status.json");
    }

    private void Update()
    {
        if (Time.realtimeSinceStartup < nextPoll) return;
        nextPoll = Time.realtimeSinceStartup + 0.25f;
        try
        {
            if (!File.Exists(requestPath))
            {
                IsDraining = false;
                return;
            }
            var request = JsonUtility.FromJson<Request>(File.ReadAllText(requestPath));
            if (request == null || string.IsNullOrEmpty(request.token)) return;
            IsDraining = true;
            File.WriteAllText(statusPath, JsonUtility.ToJson(new Status
            {
                protocolVersion = ProtocolVersion,
                token = request.token,
                active = ActiveGenerations,
                ready = ActiveGenerations == 0
            }));
            if (request.quit && ActiveGenerations == 0) Application.Quit();
        }
        catch (IOException) { /* A writer may be replacing the request. Retry next frame. */ }
        catch (UnauthorizedAccessException e) { Debug.LogWarning("Deployment handshake: " + e.Message); }
        catch (ArgumentException e) { Debug.LogWarning("Deployment handshake: " + e.Message); }
    }

    [Serializable] private sealed class Request { public string token; public bool quit; }
    [Serializable] private sealed class Status { public int protocolVersion; public string token; public int active; public bool ready; }
}
