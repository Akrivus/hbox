using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

// Paths and avatar configuration are copied on Unity's main thread. HTTP handlers use only plain data.
public static class BeatExportRuntime
{
    private static readonly object sync = new object();
    private static readonly Dictionary<string, string> directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> avatarRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, byte[]> avatarCache = new Dictionary<string, byte[]>();
    private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    private static BeatArchive archive;

    public static void RegisterChannel(string key, string directory)
    {
        lock (sync) directories[key] = Path.GetFullPath(directory);
    }

    public static void RegisterAvatars(string key, string root)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (sync) avatarRoots[key] = root;
    }

    public static void RegisterRoutes(string storageRoot)
    {
        archive = new BeatArchive(storageRoot);
        ServerSource.AddRoute("GET", "/beats", context => ServerSource.ProcessFileRequest(context, "beats.html"));
        ServerSource.AddRoute("GET", "/beats.js", context => context.Response.WriteStringAsync(
            File.ReadAllText(Path.Combine(UnityEngine.Application.streamingAssetsPath, "beats.js")), "application/javascript; charset=utf-8"));
        ServerSource.AddRoute("GET", "/api/beats/episodes", context => Handle(context, async () =>
        {
            var query = ServerSource.ParseQueryString(context.Request.Url.Query);
            query.TryGetValue("channelKey", out var key);
            var rows = FolderSource.GetBeatEpisodes(key).Select(r => new { r.channelKey, r.slug, r.title, r.generatedAt });
            await ServerSource.WriteJsonAsync(context.Response, rows);
        }));
        ServerSource.AddRoute("GET", "/api/beats/transcript", context => Handle(context, async () =>
        {
            var query = ServerSource.ParseQueryString(context.Request.Url.Query);
            query.TryGetValue("channelKey", out var key);
            query.TryGetValue("slug", out var slug);
            await ServerSource.WriteJsonAsync(context.Response, ReadEpisode(key, slug));
        }));
        ServerSource.AddRoute("GET", "/api/beats", context => Handle(context, () => ServerSource.WriteJsonAsync(context.Response, archive.List())));
        ServerSource.AddRoute("POST", "/api/beats", context => Handle(context, async () =>
        {
            if (context.Request.ContentLength64 > 1024 * 1024) throw new ArgumentException("Beat selection is too large.");
            var body = await ServerSource.ReadBodyAsStringAsync(context.Request);
            if (body.Length > 1024 * 1024) throw new ArgumentException("Beat selection is too large.");
            var request = Newtonsoft.Json.JsonConvert.DeserializeObject<SaveBeatRequest>(body);
            if (request == null) throw new ArgumentException("A beat selection is required.");
            var source = string.IsNullOrEmpty(request.sourceBeatId) ? ReadEpisode(request.channelKey, request.slug) : archive.ReadSavedSource(request.sourceBeatId);
            var beat = archive.Save(request, source);
            await ServerSource.WriteJsonAsync(context.Response, beat);
        }));
        ServerSource.AddRoute("GET", "/api/beats/avatar", context => Handle(context, async () =>
        {
            var query = ServerSource.ParseQueryString(context.Request.Url.Query);
            query.TryGetValue("channelKey", out var key);
            query.TryGetValue("speaker", out var speaker);
            query.TryGetValue("sentiment", out var sentiment);
            string root;
            lock (sync) avatarRoots.TryGetValue(key ?? "", out root);
            root = string.IsNullOrWhiteSpace(root) ? "https://raw.githubusercontent.com/Akrivus/polbol/refs/heads/main/WWW/" : root;
            if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                throw new ArgumentException("AvatarURL must be an HTTPS image directory.");
            var url = root.TrimEnd('/') + "/" + Segment(speaker) + "/" + Segment(sentiment) + ".png";
            byte[] bytes;
            lock (sync) avatarCache.TryGetValue(url, out bytes);
            if (bytes == null)
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                {
                    if (!response.IsSuccessStatusCode) throw new FileNotFoundException("Character avatar is unavailable.");
                    using (var source = await response.Content.ReadAsStreamAsync())
                    using (var output = new MemoryStream())
                    {
                        var buffer = new byte[8192];
                        int count;
                        while ((count = await source.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) > 0)
                        {
                            if (output.Length + count > 4 * 1024 * 1024) throw new InvalidDataException("Avatar exceeds 4 MB.");
                            output.Write(buffer, 0, count);
                        }
                        bytes = output.ToArray();
                    }
                }
                if (bytes.Length < 8 || bytes[0] != 137 || bytes[1] != 80 || bytes[2] != 78 || bytes[3] != 71)
                    throw new InvalidDataException("Avatar is not a PNG image.");
                lock (sync)
                {
                    if (avatarCache.Count >= 512) avatarCache.Clear();
                    avatarCache[url] = bytes;
                }
            }
            context.Response.ContentType = "image/png";
            context.Response.Headers["Cache-Control"] = "private, max-age=3600";
            await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        }));
    }

    private static string Segment(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 120 || value == "." || value == ".." || value.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0)
            throw new ArgumentException("Invalid avatar name.");
        return Uri.EscapeDataString(value);
    }

    private static BeatEpisode ReadEpisode(string key, string slug)
    {
        string directory;
        lock (sync) directories.TryGetValue(key ?? "", out directory);
        if (directory == null) throw new ArgumentException("This channel has no configured episode folder.");
        return BeatArchive.ReadEpisode(directory, key, slug);
    }

    private static async Task Handle(HttpListenerContext context, Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is ArgumentException || error is FileNotFoundException || error is Newtonsoft.Json.JsonException || error is InvalidDataException)
        {
            context.Response.StatusCode = error is FileNotFoundException ? 404 : 400;
            await ServerSource.WriteJsonAsync(context.Response, new { message = error.Message });
        }
    }
}
