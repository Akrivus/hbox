using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public sealed class BeatLine
{
    public int number;
    public int nodeIndex;
    public string speaker;
    public string text;
    public string originalText;
    public string sentiment;
}

public sealed class BeatEpisode
{
    public string channelKey;
    public string slug;
    public string title;
    public List<BeatLine> lines = new List<BeatLine>();
}

public sealed class SavedBeat
{
    public int schemaVersion = 2;
    public string id;
    public string title;
    public string channelKey;
    public string episodeSlug;
    public string episodeTitle;
    public string sourceBeatId;
    public int firstLine;
    public int lastLine;
    public DateTimeOffset savedAtUtc;
    public List<BeatLine> lines;
}

public sealed class SaveBeatRequest
{
    public string title;
    public string channelKey;
    public string slug;
    public int firstLine;
    public int lastLine;
    public string sourceBeatId;
    public List<BeatLineSelection> selections;
}

public sealed class BeatLineSelection
{
    public int number;
    public string text;
}

// Portable transcript snapshots; no Unity objects or audio are deserialized.
public sealed class BeatArchive
{
    private readonly string root;
    private readonly object sync = new object();
    public BeatArchive(string root) { this.root = Path.GetFullPath(root); }

    public static string EpisodePath(string directory, string slug)
    {
        if (string.IsNullOrWhiteSpace(slug) || slug.Length > 200 || slug == "." || slug == ".." ||
            slug.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0 || slug.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Invalid episode identifier.");
        return Path.Combine(Path.GetFullPath(directory), slug + ".json");
    }

    public static BeatEpisode ReadEpisode(string directory, string channel, string slug)
    {
        var path = EpisodePath(directory, slug);
        if (!File.Exists(path)) throw new FileNotFoundException("Episode file was not found.");
        var episode = new BeatEpisode { channelKey = channel, slug = slug, title = slug };
        // Skip embedded voice data rather than materializing a full Chat/JObject.
        using (var file = File.OpenText(path))
        using (var reader = new JsonTextReader(file) { MaxDepth = 64, DateParseHandling = DateParseHandling.None })
        {
            if (!reader.Read() || reader.TokenType != JsonToken.StartObject) throw new InvalidDataException("Invalid episode JSON.");
            while (reader.Read() && reader.TokenType != JsonToken.EndObject)
            {
                var property = (string)reader.Value;
                reader.Read();
                if (property == "Title") episode.title = reader.Value as string ?? slug;
                else if (property == "Nodes" && reader.TokenType == JsonToken.StartArray)
                {
                    var index = 0;
                    while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                    {
                        var node = new JObject();
                        if (reader.TokenType != JsonToken.StartObject) { reader.Skip(); index++; continue; }
                        while (reader.Read() && reader.TokenType != JsonToken.EndObject)
                        {
                            var name = (string)reader.Value;
                            reader.Read();
                            if (name == "Actor" || name == "Say" || name == "Line" || name == "Actions" || name == "Reactions")
                                node[name] = JToken.ReadFrom(reader);
                            else reader.Skip();
                        }
                        var speaker = (string)node["Actor"];
                        var text = (string)node["Line"];
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            var actions = (node["Actions"] as JArray)?.Values<string>() ?? Enumerable.Empty<string>();
                            text = string.Join(" ", actions.Select(a => "*" + a + "*").Concat(new[] { (string)node["Say"] }).Where(s => !string.IsNullOrWhiteSpace(s)));
                        }
                        if (!string.IsNullOrWhiteSpace(speaker) && !string.IsNullOrWhiteSpace(text))
                        {
                            var reaction = (node["Reactions"] as JArray)?.OfType<JObject>().FirstOrDefault(r => (string)r["Actor"] == speaker);
                            episode.lines.Add(new BeatLine { number = episode.lines.Count + 1, nodeIndex = index, speaker = speaker,
                                text = text, sentiment = (string)reaction?["Sentiment"] ?? "Neutral" });
                        }
                        index++;
                    }
                }
                else reader.Skip();
            }
            if (reader.TokenType != JsonToken.EndObject || reader.Read()) throw new InvalidDataException("Incomplete or invalid episode JSON.");
        }
        return episode;
    }

    public SavedBeat Save(SaveBeatRequest request, BeatEpisode episode)
    {
        if (request == null || episode == null || request.channelKey != episode.channelKey || request.slug != episode.slug)
            throw new ArgumentException("Select an episode first.");
        var choices = request.selections;
        if (choices == null) // Keep older clients and saved range-based workflows compatible.
        {
            if (request.firstLine < 1 || request.lastLine < request.firstLine || request.lastLine > episode.lines.Count)
                throw new ArgumentException("Choose a valid inclusive dialogue range.");
            if (request.lastLine - request.firstLine >= 100) throw new ArgumentException("Select at most 100 dialogue lines per beat.");
            choices = episode.lines.Skip(request.firstLine - 1).Take(request.lastLine - request.firstLine + 1)
                .Select(line => new BeatLineSelection { number = line.number }).ToList();
        }
        if (choices.Count < 1 || choices.Count > 100) throw new ArgumentException("Select between 1 and 100 dialogue lines.");
        if (choices.Any(choice => choice == null) || choices.Select(choice => choice.number).Distinct().Count() != choices.Count)
            throw new ArgumentException("Select each dialogue line only once.");
        var byNumber = choices.ToDictionary(choice => choice.number);
        if (choices.Any(choice => !episode.lines.Any(line => line.number == choice.number)))
            throw new ArgumentException("A selected dialogue line does not exist in this source.");
        var lines = episode.lines.Where(line => byNumber.ContainsKey(line.number)).Select(line => new BeatLine
        {
            number = line.number, nodeIndex = line.nodeIndex, speaker = line.speaker, sentiment = line.sentiment,
            originalText = line.originalText ?? line.text, text = byNumber[line.number].text ?? line.text
        }).ToList();
        if (lines.Any(line => string.IsNullOrWhiteSpace(line.text) || line.text.Length > 4000) || lines.Sum(line => line.text.Length) > 100000)
            throw new ArgumentException("Selected dialogue must be nonempty, at most 4,000 characters per line and 100,000 per beat.");
        var title = (request.title ?? "").Trim();
        if (title.Length > 200) throw new ArgumentException("Beat titles may contain at most 200 characters.");
        var beat = new SavedBeat { id = Guid.NewGuid().ToString("N"), title = title.Length == 0 ? episode.title : title,
            channelKey = episode.channelKey, episodeSlug = episode.slug, episodeTitle = episode.title,
            firstLine = lines.Min(line => line.number), lastLine = lines.Max(line => line.number), sourceBeatId = request.sourceBeatId,
            savedAtUtc = DateTimeOffset.UtcNow, lines = lines };
        lock (sync)
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, beat.id + ".json");
            File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(beat, Formatting.Indented));
            File.Move(path + ".tmp", path);
        }
        return beat;
    }

    public BeatEpisode ReadSavedSource(string id)
    {
        if (!Regex.IsMatch(id ?? "", "^[a-f0-9]{32}$")) throw new ArgumentException("Invalid saved beat identifier.");
        lock (sync)
        {
            var path = Path.Combine(root, id + ".json");
            if (!File.Exists(path)) throw new FileNotFoundException("Saved beat was not found.");
            var beat = JsonConvert.DeserializeObject<SavedBeat>(File.ReadAllText(path));
            if (beat?.lines == null || beat.lines.Count == 0) throw new InvalidDataException("Saved beat has no dialogue.");
            return new BeatEpisode { channelKey = beat.channelKey, slug = beat.episodeSlug, title = beat.episodeTitle, lines = beat.lines };
        }
    }

    public IReadOnlyList<SavedBeat> List()
    {
        lock (sync)
        {
            if (!Directory.Exists(root)) return Array.Empty<SavedBeat>();
            return Directory.GetFiles(root, "*.json").Where(p => Regex.IsMatch(Path.GetFileNameWithoutExtension(p), "^[a-f0-9]{32}$"))
                .Select(p => JsonConvert.DeserializeObject<SavedBeat>(File.ReadAllText(p)))
                .Where(b => b != null).OrderByDescending(b => b.savedAtUtc).ToArray();
        }
    }
}
