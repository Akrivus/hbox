using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

// Shared by every loaded show using HBOT. Reserve before sending to avoid repeat DMs after a crash.
public sealed class DiscordPremiereState
{
    private static readonly Dictionary<string, DiscordPremiereState> instances = new Dictionary<string, DiscordPremiereState>(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new object();
    private readonly string path;
    private State state;

    public static DiscordPremiereState Open(string path)
    {
        path = Path.GetFullPath(path);
        lock (instances)
        {
            if (!instances.TryGetValue(path, out var value)) instances[path] = value = new DiscordPremiereState(path);
            return value;
        }
    }

    public DiscordPremiereState(string path)
    {
        this.path = path;
        // Fail closed on unreadable state rather than forgetting which DMs were sent.
        state = File.Exists(path) ? JsonConvert.DeserializeObject<State>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Invalid Discord premiere state.") : new State();
        state.Premiered = state.Premiered ?? new HashSet<string>();
    }

    public string StreamUrl { get { lock (sync) return state.StreamUrl; } }
    public string InviteUrl { get { lock (sync) return state.InviteUrl; } }
    public bool HasInviteOverride { get { lock (sync) return state.InviteConfigured || !string.IsNullOrWhiteSpace(state.InviteUrl); } }

    public static string NormalizeInviteUrl(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Provide a Discord invite such as https://discord.gg/your-code.");
        var path = uri.Host == "discord.gg" || uri.Host == "www.discord.gg" ? uri.AbsolutePath
            : uri.Host == "discord.com" || uri.Host == "www.discord.com" ?
                (uri.AbsolutePath.StartsWith("/invite/", StringComparison.Ordinal) ? uri.AbsolutePath.Substring(7) : "") : "";
        var match = System.Text.RegularExpressions.Regex.Match(path, @"^/([A-Za-z0-9_-]{1,64})/?$");
        if (!match.Success) throw new ArgumentException("Provide a Discord invite such as https://discord.gg/your-code.");
        return "https://discord.gg/" + match.Groups[1].Value;
    }

    public void SetInviteUrl(string value)
    {
        var normalized = value == null ? null : NormalizeInviteUrl(value);
        lock (sync)
        {
            var previous = state.InviteUrl;
            var previouslyConfigured = state.InviteConfigured;
            state.InviteUrl = normalized;
            state.InviteConfigured = true;
            try { Save(); }
            catch { state.InviteUrl = previous; state.InviteConfigured = previouslyConfigured; throw; }
        }
    }

    public void SetStreamUrl(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && uri.Scheme != "http") || string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) || value.Length > 1500)
            throw new ArgumentException("Provide a valid HTTP or HTTPS stream URL.");
        lock (sync)
        {
            var previous = state.StreamUrl;
            state.StreamUrl = uri.AbsoluteUri;
            try { Save(); }
            catch { state.StreamUrl = previous; throw; }
        }
    }

    public bool ClaimPremiere(string approval)
    {
        if (string.IsNullOrWhiteSpace(approval)) return false;
        lock (sync)
        {
            if (!state.Premiered.Add(approval)) return false;
            try { Save(); }
            catch { state.Premiered.Remove(approval); throw; }
            return true;
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonConvert.SerializeObject(state));
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }

    private sealed class State
    {
        public string StreamUrl;
        public string InviteUrl;
        public bool InviteConfigured;
        public HashSet<string> Premiered = new HashSet<string>();
    }
}
