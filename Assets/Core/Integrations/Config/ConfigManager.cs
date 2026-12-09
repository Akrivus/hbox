using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

public class ConfigManager : MonoBehaviour
{
    private static readonly HashSet<ConfigManager> liveManagers = new HashSet<ConfigManager>();
    public static event Action Reloaded;
    private void Awake() => liveManagers.Add(this);
    private void OnDestroy() => liveManagers.Remove(this);

    public static int ReloadAll()
    {
        var count = 0;
        var failures = new List<string>();
        foreach (var manager in new List<ConfigManager>(liveManagers))
        {
            if (manager == null) { liveManagers.Remove(manager); continue; }
            try { manager.LoadConfigs(); count++; }
            catch (ConfigRefreshException error) { failures.AddRange(error.Failures); }
            catch (Exception error) { RecordFailure(failures, manager.ConfigLabel, error); }
        }
        // Machine-wide collectors must still refresh when a scene's configuration handler fails.
        foreach (Action handler in Reloaded?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            if (DestroyedTarget(handler)) { Reloaded -= handler; continue; }
            try { handler(); }
            catch (Exception error) { RecordFailure(failures, "reload listener " + HandlerLabel(handler), error); }
        }
        if (failures.Count > 0) throw new ConfigRefreshException(failures);
        return count;
    }
    public sealed class ConfigRefreshException : Exception
    {
        public IReadOnlyList<string> Failures { get; }
        public ConfigRefreshException(List<string> failures) : base("Config refresh errors: " + string.Join("; ", failures))
        { Failures = failures.ToArray(); }
    }
    private string ConfigLabel => "config " + Path.GetFileName(ConfigPath ?? "") + " (shared " + Path.GetFileName(SharedConfigPath ?? "") + ")";
    private static string HandlerLabel(Delegate handler) => handler.Method.DeclaringType?.FullName + "." + handler.Method.Name;
    private static void RecordFailure(List<string> failures, string scope, Exception error)
    {
        // Exception.Message and ToString can contain raw JSON, API keys or request URLs. Metadata and
        // StackTrace identify the failing component without echoing its input or credential values.
        var safe = scope + ": " + error.GetType().Name;
        failures.Add(safe);
        Debug.LogWarning("Config refresh failure in " + safe + "\n" + error.StackTrace);
    }
    public string SharedConfigPath = "hbox.json";
    public string ConfigPath = "config.json";

    private static readonly JsonMergeSettings ConfigMergeSettings = new JsonMergeSettings
    {
        MergeArrayHandling = MergeArrayHandling.Replace,
        MergeNullValueHandling = MergeNullValueHandling.Merge
    };

    private Dictionary<string, Type> casters = new Dictionary<string, Type>();
    private Dictionary<string, List<Action<object>>> handlers = new Dictionary<string, List<Action<object>>>();
    private readonly Dictionary<Delegate, UnityEngine.Object> handlerOwners = new Dictionary<Delegate, UnityEngine.Object>();
    private List<object> configs = new List<object>();
    private Dictionary<object, string> configTypes = new Dictionary<object, string>();

    private void Start()
    {
        StartCoroutine(LateStart());
    }

    private IEnumerator LateStart()
    {
        yield return new WaitForEndOfFrame();
        LoadConfigs();
    }

    public void RegisterConfig(Type cast, string type, Action<object> handler, UnityEngine.Object owner = null)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        PruneDestroyedHandlers();
        // Lambdas that only capture this have the component as their target. Explicit ownership also
        // supports closures capturing additional locals, whose delegate target is a plain managed object.
        var target = !ReferenceEquals(owner, null) ? owner : handler.Target as UnityEngine.Object;
        if (!ReferenceEquals(target, null)) handlerOwners[handler] = target;
        if (IsDestroyedHandler(handler)) { handlerOwners.Remove(handler); return; }
        casters[type] = cast;

        if (!handlers.TryGetValue(type, out var handlerList))
        {
            handlerList = new List<Action<object>>();
            handlers[type] = handlerList;
        }

        if (!handlerList.Contains(handler))
            handlerList.Add(handler);

        foreach (var config in configs)
        {
            if (config == null)
                continue;
            if (!configTypes.TryGetValue(config, out var configType))
                continue;
            if (!string.Equals(configType, type, StringComparison.OrdinalIgnoreCase))
                continue;

            handler(config);
        }
    }
    public void UnregisterConfig(string type, Action<object> handler)
    {
        if (handler == null) return;
        if (handlers.TryGetValue(type, out var list)) list.Remove(handler);
        handlerOwners.Remove(handler);
    }
    private static bool DestroyedTarget(Delegate handler) => handler.Target is UnityEngine.Object target && target == null;
    private bool IsDestroyedHandler(Delegate handler) => DestroyedTarget(handler) ||
        (handlerOwners.TryGetValue(handler, out var owner) && owner == null);
    private void PruneDestroyedHandlers()
    {
        var dead = new List<Delegate>();
        foreach (var list in handlers.Values)
            foreach (var handler in list.ToArray())
                if (IsDestroyedHandler(handler)) { list.Remove(handler); dead.Add(handler); }
        foreach (var handler in dead) handlerOwners.Remove(handler);
    }

    public void LoadConfigs()
    {
        PruneDestroyedHandlers();
        JArray j;
        try { j = LoadMergedConfigArray(); }
        catch (Exception error)
        {
            var readFailures = new List<string>(); RecordFailure(readFailures, ConfigLabel, error);
            throw new ConfigRefreshException(readFailures);
        }
        if (j == null)
            return;

        var loaded = new List<object>();
        var types = new Dictionary<object, string>();
        var failures = new List<string>();
        foreach (var i in j)
        {
            if (!(i is JObject)) continue;
            var type = i["Type"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(type))
                continue;
            if (!handlers.ContainsKey(type))
                continue;
            try
            {
                var obj = JsonConvert.DeserializeObject(i.ToString(), casters[type]);
                if (obj == null) throw new InvalidDataException("Configuration block could not be deserialized.");
                loaded.Add(obj);
                types[obj] = type;
            }
            catch (Exception error) { RecordFailure(failures, ConfigLabel + ", block " + type, error); }
        }
        // Replace cached settings so newly registered handlers never replay stale reloads.
        configs = loaded;
        configTypes = types;
        foreach (var obj in loaded)
            foreach (var handler in handlers[types[obj]].ToArray())
            {
                // Another handler may have unloaded its scene since the callback snapshot was taken.
                if (IsDestroyedHandler(handler)) continue;
                try { handler(obj); }
                catch (Exception error) { RecordFailure(failures, ConfigLabel + ", handler " + HandlerLabel(handler), error); }
            }
        if (failures.Count > 0) throw new ConfigRefreshException(failures);
    }

    private JArray LoadMergedConfigArray()
    {
        var shared = LoadConfigArray(SharedConfigPath);
        var specific = LoadConfigArray(ConfigPath);

        if (shared == null)
            return specific;
        if (specific == null)
            return shared;

        var mergedConfigs = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var configOrder = new List<string>();

        MergeConfigArrayInto(shared, mergedConfigs, configOrder);
        MergeConfigArrayInto(specific, mergedConfigs, configOrder);

        var result = new JArray();
        foreach (var type in configOrder)
            result.Add(mergedConfigs[type]);

        return result;
    }

    private static JArray LoadConfigArray(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        var json = File.ReadAllText(path);
        return JArray.Parse(json);
    }

    public static T LoadConfig<T>(string path, string type) where T : class
    {
        if (string.IsNullOrWhiteSpace(type))
            return null;

        var configs = LoadConfigArray(path);
        if (configs == null) return null;

        foreach (var token in configs)
            if (token is JObject config && string.Equals(config["Type"]?.Value<string>(), type, StringComparison.OrdinalIgnoreCase))
                return config.ToObject<T>();

        return null;
    }

    private static void MergeConfigArrayInto(JArray source, Dictionary<string, JObject> mergedConfigs, List<string> configOrder)
    {
        foreach (var token in source)
        {
            if (!(token is JObject config))
                continue;

            var type = config["Type"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(type))
                continue;

            if (mergedConfigs.TryGetValue(type, out var existingConfig))
            {
                existingConfig.Merge(config, ConfigMergeSettings);
                continue;
            }

            mergedConfigs[type] = (JObject)config.DeepClone();
            configOrder.Add(type);
        }
    }

    public async Task SaveConfigs()
    {
        var json = JsonConvert.SerializeObject(configs);
        await File.WriteAllTextAsync(ConfigPath, json);
    }
}
