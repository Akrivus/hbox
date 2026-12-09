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
            Debug.Log("PASS: native Unity refresh lifecycle, destroyed owned closure, healthy subscriber and Discord parent-scene registration checks.");
            EditorApplication.Exit(0);
        }
        catch (Exception error) { Debug.LogError(error); EditorApplication.Exit(1); }
        finally { UnityEngine.Object.DestroyImmediate(root); }
    }
}
#endif
