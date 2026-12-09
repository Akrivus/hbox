using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public sealed class YouTubeChatMessage
{
    public string id;
    public string videoId;
    public string liveChatId;
    public string authorChannelId;
    public string authorName;
    public string authorProfileImageUrl;
    public string text;
    public string type;
    public string publishedAt;
    public DateTimeOffset receivedAtUtc;
    public string discordMessageId;
    public string discordChannelId;
    public int deliveryAttempts;
    public DateTimeOffset nextDeliveryAtUtc;
    public string deliveryError;
    [JsonIgnore] public string StreamUrl => "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(videoId);
    [JsonIgnore] public string Nonce => YouTubeChatStore.Identity(videoId + "\n" + id).Substring(0, 24);
}

public sealed class YouTubeChatCursor
{
    public string videoId;
    public string liveChatId;
    public string pageToken;
    public DateTimeOffset nextPollAtUtc;
    public string errorReason;
    public string errorDetailReason;
    public int? errorStatusCode;
    public string errorStage;
}

// Write each message before committing its continuation token. A failed batch can safely be replayed.
public sealed class YouTubeChatStore
{
    private readonly string root;
    private readonly object sync = new object();
    private readonly Dictionary<string, YouTubeChatMessage> messages = new Dictionary<string, YouTubeChatMessage>();
    private YouTubeChatCursor cursor;

    public YouTubeChatStore(string root)
    {
        this.root = Path.GetFullPath(root);
        var statePath = Path.Combine(this.root, "cursor.json");
        cursor = File.Exists(statePath) ? JsonConvert.DeserializeObject<YouTubeChatCursor>(File.ReadAllText(statePath))
            ?? throw new InvalidDataException("Invalid YouTube chat cursor.") : new YouTubeChatCursor();
        var directory = Path.Combine(this.root, "messages");
        if (Directory.Exists(directory))
            foreach (var file in Directory.GetFiles(directory, "*.json"))
            {
                var message = JsonConvert.DeserializeObject<YouTubeChatMessage>(File.ReadAllText(file));
                if (message == null || string.IsNullOrWhiteSpace(message.id) || string.IsNullOrWhiteSpace(message.videoId))
                    throw new InvalidDataException("Invalid YouTube chat message archive.");
                messages[Key(message)] = message;
            }
    }

    public static string Identity(string value)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }
    private static string Key(YouTubeChatMessage message) => Identity(message.videoId + "\n" + message.id);
    private static T Copy<T>(T value) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(value));
    private void Write(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(value, Formatting.Indented));
        if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
        else File.Move(path + ".tmp", path);
    }
    public YouTubeChatCursor Cursor { get { lock (sync) return Copy(cursor); } }
    public int PendingCount { get { lock (sync) return messages.Values.Count(m => string.IsNullOrEmpty(m.discordMessageId)); } }
    public int Count { get { lock (sync) return messages.Count; } }
    public IReadOnlyList<YouTubeChatMessage> ForClustering()
    {
        lock (sync) return messages.Values.Select(Copy).ToArray();
    }

    public void SetCursor(YouTubeChatCursor value)
    {
        lock (sync) { Write(Path.Combine(root, "cursor.json"), value); cursor = Copy(value); }
    }

    public int Capture(string videoId, string liveChatId, JObject page, DateTimeOffset now, string ignoredAuthorChannelId = null)
    {
        var added = 0;
        lock (sync)
        {
            foreach (var item in page["items"] as JArray ?? new JArray())
            {
                var snippet = item["snippet"];
                var type = (string)snippet?["type"];
                // Save all viewer-authored text so natural requests in any language are not lost to a keyword filter.
                var text = type == "textMessageEvent" ? (string)snippet?["textMessageDetails"]?["messageText"]
                    : type == "superChatEvent" ? (string)snippet?["superChatDetails"]?["userComment"] : null;
                var id = (string)item["id"];
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(text)) continue;
                var message = new YouTubeChatMessage { id = id, videoId = videoId, liveChatId = liveChatId,
                    authorChannelId = (string)item["authorDetails"]?["channelId"] ?? (string)snippet?["authorChannelId"],
                    authorName = (string)item["authorDetails"]?["displayName"] ?? "YouTube viewer",
                    authorProfileImageUrl = (string)item["authorDetails"]?["profileImageUrl"],
                    text = text, type = type, publishedAt = (string)snippet?["publishedAt"], receivedAtUtc = now };
                var key = Key(message);
                if (!string.IsNullOrWhiteSpace(ignoredAuthorChannelId) && message.authorChannelId == ignoredAuthorChannelId) continue;
                if (messages.ContainsKey(key)) continue;
                Write(Path.Combine(root, "messages", key + ".json"), message);
                messages.Add(key, message); added++;
            }
        }
        return added;
    }

    public YouTubeChatMessage NextDelivery(DateTimeOffset now)
    {
        lock (sync) return Copy(messages.Values.Where(m => string.IsNullOrEmpty(m.discordMessageId) && m.nextDeliveryAtUtc <= now)
            .OrderBy(m => m.receivedAtUtc).FirstOrDefault());
    }

    public void Delivered(YouTubeChatMessage message, string channelId, string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) throw new InvalidDataException("Discord did not confirm the message ID.");
        lock (sync)
        {
            var key = Key(message); var next = Copy(messages[key]);
            next.discordMessageId = messageId; next.discordChannelId = channelId; next.deliveryError = null;
            Write(Path.Combine(root, "messages", key + ".json"), next); messages[key] = next;
        }
    }

    public void DeliveryFailed(YouTubeChatMessage message, DateTimeOffset now, string safeError)
    {
        lock (sync)
        {
            var key = Key(message); var next = Copy(messages[key]); next.deliveryAttempts++;
            next.nextDeliveryAtUtc = now.AddSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(next.deliveryAttempts - 1, 6))));
            next.deliveryError = safeError;
            Write(Path.Combine(root, "messages", key + ".json"), next); messages[key] = next;
        }
    }

    public IReadOnlyList<YouTubeChatMessage> Recent(int limit = 20)
    {
        lock (sync) return messages.Values.OrderByDescending(m => m.receivedAtUtc).Take(Math.Max(1, Math.Min(limit, 100))).Select(Copy).ToArray();
    }
}
