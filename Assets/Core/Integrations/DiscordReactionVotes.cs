using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

// Keep the applied weight, since removal events have no member/role information.
public sealed class DiscordReactionVotes
{
    private static readonly Dictionary<string, DiscordReactionVotes> instances = new Dictionary<string, DiscordReactionVotes>(StringComparer.OrdinalIgnoreCase);
    public static DiscordReactionVotes Open(string path, Action<string> warn)
    {
        path = Path.GetFullPath(path);
        lock (instances)
        {
            if (!instances.TryGetValue(path, out var value)) instances[path] = value = new DiscordReactionVotes(path, warn);
            return value;
        }
    }
    private readonly string path;
    private readonly Action<string> warn;
    private readonly object sync = new object();
    private readonly Dictionary<string, int> weights;

    public DiscordReactionVotes(string path, Action<string> warn)
    {
        this.path = path;
        this.warn = warn;
        try
        {
            weights = File.Exists(path) ? JsonConvert.DeserializeObject<Dictionary<string, int>>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) { warn?.Invoke($"Discord reaction weights could not be loaded: {e.Message}"); }
        weights = weights ?? new Dictionary<string, int>(StringComparer.Ordinal);
    }

    public void Apply(string channelId, string messageId, string userId, string emoji, bool isAdd, int weight, Func<int, bool> apply)
    {
        var key = $"{channelId}/{messageId}/{userId}/{emoji}";
        lock (sync)
        {
            var known = weights.TryGetValue(key, out var previous);
            if ((isAdd && known && previous > 0) || (!isAdd && known && previous == 0)) return;
            // Untracked reactions predate weighting and contributed one vote.
            var delta = isAdd ? weight : -(known ? previous : 1);
            if (!apply(delta)) return;
            weights[key] = isAdd ? weight : 0;
            Save();
        }
    }

    public (int Up, int Down) GetVotes(string channel, string message, string user)
    {
        lock (sync)
        {
            weights.TryGetValue($"{channel}/{message}/{user}/Up", out var up);
            weights.TryGetValue($"{channel}/{message}/{user}/Down", out var down);
            return (up, down);
        }
    }

    public void ImportMessageVotes(string sourceChannel, string sourceMessage, string targetChannel, string targetMessage, string user)
    {
        if (string.IsNullOrWhiteSpace(sourceChannel) || string.IsNullOrWhiteSpace(sourceMessage)) return;
        lock (sync)
        {
            var changed = false;
            foreach (var direction in new[] { "Up", "Down" })
            {
                var target = $"{targetChannel}/{targetMessage}/{user}/{direction}";
                if (!weights.ContainsKey(target) && weights.TryGetValue($"{sourceChannel}/{sourceMessage}/{user}/{direction}", out var weight))
                {
                    weights[target] = weight;
                    changed = true;
                }
            }
            if (changed) Save();
        }
    }

    // Buttons and original-message reactions share these entries, so each person is counted once.
    public bool Select(string channel, string message, string user, string choice, int weight, Func<int, int, bool> apply)
    {
        if (choice != "Up" && choice != "Down" && choice != "Clear") return false;
        lock (sync)
        {
            var previous = GetVotes(channel, message, user);
            var up = choice == "Up" ? (previous.Up > 0 ? previous.Up : weight) : 0;
            var down = choice == "Down" ? (previous.Down > 0 ? previous.Down : weight) : 0;
            if (up == previous.Up && down == previous.Down) return true;
            if (!apply(up - previous.Up, down - previous.Down)) return false;
            weights[$"{channel}/{message}/{user}/Up"] = up;
            weights[$"{channel}/{message}/{user}/Down"] = down;
            Save();
            return true;
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(weights));
            if (File.Exists(path)) File.Replace(temporaryPath, path, null);
            else File.Move(temporaryPath, path);
        }
        catch (Exception e) { warn?.Invoke($"Discord reaction weights could not be saved: {e.Message}"); }
    }

    public IReadOnlyList<string> GetUpvoters(string channelId, string messageId)
    {
        var prefix = $"{channelId}/{messageId}/";
        var users = new HashSet<string>(StringComparer.Ordinal);
        lock (sync)
            foreach (var pair in weights)
                if (pair.Value > 0 && pair.Key.StartsWith(prefix, StringComparison.Ordinal) && pair.Key.EndsWith("/Up", StringComparison.Ordinal))
                    users.Add(pair.Key.Substring(prefix.Length, pair.Key.Length - prefix.Length - 3));
        return new List<string>(users);
    }
}
