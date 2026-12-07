using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace UnityEngine { public static class Application { public static string streamingAssetsPath = Path.GetFullPath("Assets/StreamingAssets"); } }
public sealed class ReplayStatusRecord { public string channelKey; public string slug; public string title; public string generatedAt; }
public static class FolderSource
{
    public static IReadOnlyList<ReplayStatusRecord> GetBeatEpisodes(string key) => new[] {
        new ReplayStatusRecord { channelKey = "polbots", slug = "fixture", title = "The misplaced transcript", generatedAt = "2026-12-06" } };
}
public static class ServerSource
{
    public static readonly Dictionary<string, Func<HttpListenerContext, Task>> Routes = new Dictionary<string, Func<HttpListenerContext, Task>>();
    public static void AddRoute(string method, string path, Func<HttpListenerContext, Task> handler) => Routes[method + " " + path] = handler;
    public static Task ProcessFileRequest(HttpListenerContext context, string path) => context.Response.WriteStringAsync(File.ReadAllText(Path.Combine(UnityEngine.Application.streamingAssetsPath, path)), "text/html");
    public static Task WriteJsonAsync(HttpListenerResponse response, object payload) => response.WriteStringAsync(JsonConvert.SerializeObject(payload), "application/json");
    public static async Task<string> ReadBodyAsStringAsync(HttpListenerRequest request) { using (var reader = new StreamReader(request.InputStream)) return await reader.ReadToEndAsync(); }
    public static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in query.TrimStart('?').Split('&')) { var parts = pair.Split(new[] { '=' }, 2); if (parts.Length == 2) result[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1].Replace("+", " ")); }
        return result;
    }
}
public static class HttpExtensions
{
    public static async Task WriteStringAsync(this HttpListenerResponse response, string text, string type)
    { response.ContentType = type; var bytes = Encoding.UTF8.GetBytes(text); await response.OutputStream.WriteAsync(bytes, 0, bytes.Length); }
}
