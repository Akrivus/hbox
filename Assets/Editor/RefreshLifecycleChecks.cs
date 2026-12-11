#if UNITY_EDITOR
using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

// Run in an isolated editor process: -batchmode -executeMethod RefreshLifecycleChecks.Run
// No scenes, credentials, network transports, model calls or production settings are used.
public static class RefreshLifecycleChecks
{
    public static void Run()
    {
        var root = new GameObject("Refresh lifecycle checks");
        try
        {
            var directory = Path.GetFullPath("Temp/RefreshLifecycleChecks"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "config.json");
            File.WriteAllText(path, "[{\"Type\":\"discord\",\"WebhookURLs\":{}}]");
            var manager = root.AddComponent<ConfigManager>();
            manager.SharedConfigPath = Path.Combine(directory, "missing-shared.json"); manager.ConfigPath = path;
            var context = root.AddComponent<ChatManagerContext>();
            context.ConfigManager = manager;
            typeof(ChatManagerContext).GetField("key", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(context, "refresh-check");
            var consumer = root.AddComponent<DiscordManager>();
            typeof(DiscordManager).GetField("managerContext", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(consumer, context);
            manager.RegisterConfig(typeof(DiscordConfigs), "discord", value => consumer.Configure((DiscordConfigs)value), consumer);
            UnityEngine.Object.DestroyImmediate(consumer);
            var applied = 0;
            manager.RegisterConfig(typeof(DiscordConfigs), "discord", _ => applied++);
            manager.LoadConfigs();
            if (applied != 1) throw new Exception("Healthy subscriber did not receive the refreshed config.");
            // Exercise the actual Discord component's Start registration and OnDestroy unregistration.
            // A different manager avoids replaying cached settings to an edit-mode coroutine.
            var scopedManager = root.AddComponent<ConfigManager>();
            scopedManager.SharedConfigPath = manager.SharedConfigPath; scopedManager.ConfigPath = path;
            context.ConfigManager = scopedManager;
            var scopedConsumer = root.AddComponent<DiscordManager>();
            typeof(DiscordManager).GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(scopedConsumer, null);
            UnityEngine.Object.DestroyImmediate(scopedConsumer);
            scopedManager.LoadConfigs();
            CheckRetiredSoccerContext(root, directory);
            Debug.Log("PASS: native Unity refresh lifecycle, destroyed owned closure, healthy subscriber and Discord parent-scene registration checks.");
            EditorApplication.Exit(0);
        }
        catch (Exception error) { Debug.LogError(error); EditorApplication.Exit(1); }
        finally { UnityEngine.Object.DestroyImmediate(root); }
    }

    private static void CheckRetiredSoccerContext(GameObject root, string directory)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var host = new GameObject("Retired soccer config check");
        host.transform.SetParent(root.transform);
        var manager = host.AddComponent<ConfigManager>();
        var path = Path.Combine(directory, "soccer.json");
        File.WriteAllText(path, "[{\"Type\":\"soccer\",\"GameOnStart\":false,\"GameOnBatchEnd\":false}]");
        manager.ConfigPath = path; manager.SharedConfigPath = Path.Combine(directory, "absent.json");
        var context = host.AddComponent<ChatManagerContext>(); context.ConfigManager = manager;
        var sourceObject = new GameObject("Inactive soccer component");
        sourceObject.SetActive(false); // Keep the parent context discoverable without starting vendor services.
        sourceObject.transform.SetParent(host.transform);
        var source = sourceObject.AddComponent<SoccerGameSource>();
        // Register through the production method without installing unrelated global/vendor event listeners.
        typeof(SoccerGameSource).GetField("emissionEventsRegistered", flags).SetValue(source, true);
        typeof(SoccerGameSource).GetField("announcerEmitBound", flags).SetValue(source, true);
        typeof(SoccerGameSource).GetMethod("TryRegisterRuntimeBindings", flags).Invoke(source, null);
        if (!ReferenceEquals(typeof(SoccerGameSource).GetField("registeredConfigManager", flags).GetValue(source), manager))
            throw new Exception("Soccer did not bind to its own parent config manager.");
        var calls = 0;
        manager.RegisterConfig(typeof(SoccerConfigs), "soccer", _ => calls++);
        // Die disposes the binding bag before Unity destroys the context object: exactly the reported state.
        typeof(ChatManagerContext).GetMethod("Die", flags).Invoke(context, null);
        if (!context.Dead || context == null) throw new Exception("Expected a retired, still-alive Unity context.");
        host.SetActive(false); // A retired parent must not fall through to the active ancestor's context.
        manager.LoadConfigs();
        if (calls != 1) throw new Exception("Retired soccer callback prevented healthy config handlers from running.");
        if (typeof(SoccerGameSource).GetField("registeredConfigManager", flags).GetValue(source) != null)
            throw new Exception("Retired soccer source kept its config subscription.");
        typeof(SoccerGameSource).GetMethod("TryRegisterRuntimeBindings", flags).Invoke(source, null);
        source.Configure(new SoccerConfigs());
        if ((bool)typeof(SoccerGameSource).GetField("eventsBound", flags).GetValue(source))
            throw new Exception("Soccer rebound to a disposed context binding bag.");
        UnityEngine.Object.DestroyImmediate(source);
        manager.LoadConfigs();
        if (calls != 2) throw new Exception("Destroyed soccer source blocked subsequent refresh.");
        Debug.Log("PASS: actual soccer refresh after context retirement skips disposed bindings, unregisters callbacks and preserves healthy config handlers.");
    }
}
#endif
