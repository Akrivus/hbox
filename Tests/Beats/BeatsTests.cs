using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public static class BeatsTests
{
    private static int checks;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
    private static void Reject(Action action) { try { action(); } catch (ArgumentException) { checks++; return; } throw new Exception("Expected validation failure."); }
    public static async Task Main(string[] args)
    {
        var root = Path.GetFullPath("Temp/BeatsTests/data/" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var nodes = new JArray {
            new JObject { ["Actor"] = "United Nations", ["Line"] = "Hold on. I think I found it. Transcript, timestamp, full context, intact.", ["AudioData"] = new string('a', 100000), ["Thoughts"] = "PRIVATE" },
            new JObject { ["Actor"] = "Israel", ["Line"] = "No, that is not— why is it in the wrong folder?" },
            new JObject { ["Actor"] = "European Union", ["Line"] = "Because Britain saved it under Exhibit_A and then moved it into Drafts by accident." },
            new JObject { ["Actor"] = "Britain", ["Line"] = "I did no such thing. I may have improved it.", ["Reactions"] = new JArray(new JObject { ["Actor"] = "Britain", ["Sentiment"] = "Smug" }) },
            new JObject { ["Actor"] = "Palestine", ["Line"] = "*leans in* Read it." },
            new JObject { ["Actor"] = "United Nations", ["Line"] = "*silence, then scrolls* It says: we stole their land." },
            new JObject { ["Actor"] = "Israel", ["Line"] = "That is out of context." },
            new JObject { ["Actor"] = "Britain", ["Actions"] = new JArray("sighs"), ["Say"] = "Привет 🌍 — café" },
            new JObject { ["Actor"] = JValue.CreateNull(), ["Line"] = "Not dialogue" }
        };
        var path = Path.Combine(root, "fixture.json");
        File.WriteAllText(path, new JObject { ["Title"] = "The misplaced transcript", ["Nodes"] = nodes, ["Other"] = new JObject { ["Nested"] = true } }.ToString());
        var episode = BeatArchive.ReadEpisode(root, "polbots", "fixture");
        Check(episode.lines.Count == 8 && episode.title == "The misplaced transcript", "Transcript and title parsed.");
        Check(episode.lines[3].sentiment == "Smug" && episode.lines[0].sentiment == "Neutral", "Expression avatars mapped.");
        Check(episode.lines[7].text == "*sighs* Привет 🌍 — café", "Fallback preserves actions and Unicode.");
        Check(episode.lines[7].nodeIndex == 7 && episode.lines[7].number == 8, "Original node indices retained.");
        foreach (var slug in new[] { "../fixture", "..\\fixture", "C:fixture", "..", "/fixture" }) Reject(() => BeatArchive.EpisodePath(root, slug));
        var archivePath = Path.Combine(root, "beats"); var archive = new BeatArchive(archivePath);
        var request = new SaveBeatRequest { channelKey = "polbots", slug = "fixture", firstLine = 2, lastLine = 7, title = "  Folder trouble  " };
        var saved = archive.Save(request, episode);
        Check(saved.lines.Count == 6 && saved.lines[0].speaker == "Israel" && saved.lines.Last().text == "That is out of context.", "Inclusive range exact.");
        Check(saved.title == "Folder trouble" && saved.id.Length == 32, "Stable saved identity and trimmed title.");
        Check(!File.ReadAllText(Path.Combine(archivePath, saved.id + ".json")).Contains("PRIVATE"), "Private generation fields excluded.");
        Check(!File.ReadAllText(Path.Combine(archivePath, saved.id + ".json")).Contains("AudioData"), "Audio excluded from saved beats.");
        request.firstLine = 0; Reject(() => archive.Save(request, episode)); request.firstLine = 7; request.lastLine = 2; Reject(() => archive.Save(request, episode));
        request.firstLine = 1; request.lastLine = 9; Reject(() => archive.Save(request, episode)); request.lastLine = 2;
        request.channelKey = "other"; Reject(() => archive.Save(request, episode)); request.channelKey = "polbots";
        request.title = new string('x', 201); Reject(() => archive.Save(request, episode)); request.title = "";
        var one = archive.Save(new SaveBeatRequest { channelKey = "polbots", slug = "fixture", firstLine = 8, lastLine = 8 }, episode);
        Check(one.lines.Count == 1 && one.title == episode.title, "Single-line range and default title.");
        File.Move(path, path + ".moved");
        Check(new BeatArchive(archivePath).List().Count == 2 && new BeatArchive(archivePath).List().Any(b => b.lines.Last().text.Contains("Привет")), "Snapshots survive process reload and source move.");
        var editedRequest = new SaveBeatRequest { channelKey = "polbots", slug = "fixture", selections = new System.Collections.Generic.List<BeatLineSelection> {
            new BeatLineSelection { number = 7 }, new BeatLineSelection { number = 2 }, new BeatLineSelection { number = 4, text = "I may have improved it. Just a little." } } };
        var edited = archive.Save(editedRequest, episode);
        Check(edited.lines.Select(line => line.number).SequenceEqual(new[] { 2, 4, 7 }), "Individual selections skip middle dialogue and retain episode order.");
        Check(edited.lines[1].text == "I may have improved it. Just a little." && edited.lines[1].originalText == episode.lines[3].text, "Edited text and original dialogue are stored separately.");
        Check(episode.lines[3].text == "I did no such thing. I may have improved it." && edited.lines[1].speaker == "Britain" && edited.lines[1].nodeIndex == 3, "Source episode, character attribution, and node identity are preserved.");
        var childRequest = new SaveBeatRequest { channelKey = "polbots", slug = "fixture", sourceBeatId = edited.id,
            selections = new System.Collections.Generic.List<BeatLineSelection> { new BeatLineSelection { number = 4, text = "A second edit." } } };
        var child = archive.Save(childRequest, archive.ReadSavedSource(edited.id));
        Check(child.id != edited.id && child.sourceBeatId == edited.id && child.lines.Single().originalText == episode.lines[3].text, "Saved beats can be edited without a source file; original text survives further edits.");
        Check(archive.ReadSavedSource(edited.id).lines[1].text == "I may have improved it. Just a little.", "Saving a new copy never overwrites its parent beat.");
        Reject(() => archive.Save(new SaveBeatRequest { channelKey = "polbots", slug = "fixture", selections = new System.Collections.Generic.List<BeatLineSelection>() }, episode));
        foreach (var choices in new[] {
            new[] { new BeatLineSelection { number = 2 }, new BeatLineSelection { number = 2 } },
            new[] { new BeatLineSelection { number = 999 } },
            new[] { new BeatLineSelection { number = 4, text = "   " } },
            new[] { new BeatLineSelection { number = 4, text = new string('x', 4001) } },
            new BeatLineSelection[] { null } })
            Reject(() => archive.Save(new SaveBeatRequest { channelKey = "polbots", slug = "fixture", selections = choices.ToList() }, episode));
        Reject(() => archive.ReadSavedSource("../fixture"));
        Check(new BeatArchive(archivePath).List().Single(beat => beat.id == edited.id).lines[1].text == edited.lines[1].text, "Edited selections survive archive reload.");
        File.Move(path + ".moved", path);
        BeatExportRuntime.RegisterChannel("polbots", root);
        BeatExportRuntime.RegisterAvatars("polbots", "https://raw.githubusercontent.com/Akrivus/hbox-vault/refs/heads/main/WWW/polbots/");
        BeatExportRuntime.RegisterRoutes(archivePath);
        Console.WriteLine($"PASS: {checks} beat archive checks; production HTTP routes compiled and registered.");
        if (!args.Contains("--http") && !args.Contains("--serve")) return;
        using (var listener = new HttpListener())
        {
            listener.Prefixes.Add("http://localhost:18789/"); listener.Start();
            var server = Task.Run(async () => {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); } catch { break; }
                    try {
                        if (ServerSource.Routes.TryGetValue(context.Request.HttpMethod + " " + context.Request.Url.AbsolutePath, out var handler)) await handler(context);
                        else context.Response.StatusCode = 404;
                    } catch (Exception error) { context.Response.StatusCode = 500; await context.Response.WriteStringAsync(error.Message, "text/plain"); }
                    finally { context.Response.Close(); }
                }
            });
            using (var client = new HttpClient())
            {
                Check((await client.GetStringAsync("http://localhost:18789/api/beats/episodes")).Contains("fixture"), "Episode list endpoint.");
                Check((await client.GetStringAsync("http://localhost:18789/api/beats/transcript?channelKey=polbots&slug=fixture")).Contains("Smug"), "Transcript endpoint.");
                var response = await client.PostAsync("http://localhost:18789/api/beats", new StringContent(JsonConvert.SerializeObject(request), Encoding.UTF8, "application/json"));
                Check(response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync()).Contains("firstLine"), "Save endpoint.");
                response = await client.PostAsync("http://localhost:18789/api/beats", new StringContent(JsonConvert.SerializeObject(editedRequest), Encoding.UTF8, "application/json"));
                var apiBeat = JsonConvert.DeserializeObject<SavedBeat>(await response.Content.ReadAsStringAsync());
                Check(response.IsSuccessStatusCode && apiBeat.lines.Select(line => line.number).SequenceEqual(new[] { 2, 4, 7 }), "HTTP save accepts noncontiguous selections and edits.");
                File.Move(path, path + ".moved");
                childRequest.sourceBeatId = apiBeat.id;
                response = await client.PostAsync("http://localhost:18789/api/beats", new StringContent(JsonConvert.SerializeObject(childRequest), Encoding.UTF8, "application/json"));
                Check(response.IsSuccessStatusCode && JsonConvert.DeserializeObject<SavedBeat>(await response.Content.ReadAsStringAsync()).lines.Single().text == "A second edit.", "HTTP resave uses stored beat snapshot when episode has moved.");
                File.Move(path + ".moved", path);
                response = await client.GetAsync("http://localhost:18789/api/beats/transcript?channelKey=polbots&slug=..%2Ffixture");
                Check(response.StatusCode == HttpStatusCode.BadRequest, "Traversal returns 400.");
                response = await client.GetAsync("http://localhost:18789/api/beats/transcript?channelKey=polbots&slug=absent");
                Check(response.StatusCode == HttpStatusCode.NotFound, "Missing source returns 404.");
            }
            Console.WriteLine($"PASS: {checks} beat archive and HTTP checks.");
            if (args.Contains("--serve")) { Console.WriteLine("Beat fixture server: http://localhost:18789/beats"); await Task.Delay(-1); }
            listener.Stop(); await server;
        }
    }
}
