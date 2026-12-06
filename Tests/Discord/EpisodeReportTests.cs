using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

static class EpisodeReportTests
{
    public static async Task Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "episode-reports");
        var archive = new EpisodeReportArchive(root);
        var at = DateTimeOffset.Parse("2026-12-02T15:00:00-07:00");
        EpisodeReportJob Job(string channel = "polbots") => new EpisodeReportJob {
            ChannelKey = channel, ChannelName = channel, EpisodeId = "a-test-episode", Title = "The match",
            StartedAtUtc = at.AddMinutes(-5), CompletedAtUtc = at,
            Cast = new List<EpisodeReportActor> { new EpisodeReportActor { Name = "USA", Costume = "<:US:123>" } },
            Lines = new List<EpisodeReportLine> { new EpisodeReportLine { Speaker = "USA", Text = "France won the match." } }
        };
        void Check(bool condition, string message) { if (!condition) throw new Exception("Episode archive: " + message); }
        Check(archive.Enqueue(Job(), false, false) == null && archive.Enqueue(Job(), true, true) == null,
            "aborted and skipped playback is not reported");
        var job = Job(); var id = archive.Enqueue(job, true, false);
        archive = new EpisodeReportArchive(root);
        Check(archive.NextPending(at).Id == id, "queued transcript survives restart");
        var window = await archive.ReadWindowAsync("polbots", at.AddHours(-24), at.AddSeconds(1));
        Check(window.PendingReports == 1 && window.Reports.Count == 0 && window.CoverageStartedAtUtc == at.AddMinutes(-5), "pending coverage is explicit");
        archive.RetryLater(job, at);
        Check(archive.NextPending(at) == null && archive.NextPending(at.AddSeconds(31)).Attempts == 1, "failure backs off durably");
        var calls = 0;
        var summary = await EpisodeReportArchive.SummarizeAsync(job, (instructions, transcript) => {
            calls++; Check(transcript.Contains("France won") && !transcript.Contains("Thoughts:"), "uses played source");
            return Task.FromResult("France won the match, leaving USA frustrated.");
        });
        archive.Complete(job, summary, at.AddSeconds(40));
        Check(calls == 1 && archive.NextPending(at.AddHours(1)) == null, "short episode needs one report call");
        Check(File.Exists(Path.Combine(root, "polbots", "sources", id + ".json")), "source retained for PBNN");
        var replay = Job(); replay.IsReplay = true; replay.CompletedAtUtc = at.AddHours(1);
        Check(archive.Enqueue(replay, true, false) == id && archive.NextPending(at.AddHours(2)) == null, "replay reuses report");
        window = await archive.ReadWindowAsync("polbots", at.AddDays(-1), at.AddHours(2));
        Check(window.Reports.Count == 1 && window.Reports[0].Airings.Count == 2, "distinct airings without duplicate story events");
        Check(EpisodeReportArchive.RecapText(window).Contains("<:US:123>") && EpisodeReportArchive.RecapText(window).Contains("aired 2 times"), "costume and replay context retained");
        window = await archive.ReadWindowAsync("polbots", at.AddHours(1), at.AddHours(2));
        Check(EpisodeReportArchive.RecapText(window).Contains("REPLAY"), "replay-only window labeled");
        window = await archive.ReadWindowAsync("polbots", at.AddMinutes(-1), at);
        Check(window.Reports.Count == 0, "end-exclusive time boundary");
        window = await archive.ReadWindowAsync("polbots", at, at.AddSeconds(1));
        Check(window.Reports.Count == 1, "inclusive start, UTC offset handled");
        var changed = Job(); changed.Lines[0].Text = "USA won instead.";
        Check(archive.Enqueue(changed, true, false) != id, "changed playback gets new report");
        var other = Job("another-ip"); archive.Enqueue(other, true, false); archive.Complete(other, "Another story.", at);
        Check((await archive.ReadWindowAsync("another-ip", at.AddHours(-1), at.AddHours(1))).Reports.Single().Report.ChannelKey == "another-ip", "IP archives are isolated");
        Check(EpisodeReportArchive.Compact(string.Join(" ", Enumerable.Repeat("long", 300))).Length <= 500, "hard report size bound");
        var state = new DiscordRecapService(Path.Combine(testRoot, "migration"));
        state.Save("1-2-3", at, "legacy bulletin"); state.SavePending("1-2-3", at, "legacy pending");
        state.MigrateIdentity("1-2-3", "1-polbots-3");
        Check(state.Load("1-polbots-3").Bulletin == "legacy bulletin", "checkpoint migrates to IP identity");
        state.CommitPending("1-polbots-3", state.LoadPending("1-polbots-3"));
        state.MigrateIdentity("1-2-3", "1-polbots-3");
        Check(state.LoadPending("1-polbots-3") == null, "legacy pending cannot resurrect after delivery");
        Console.WriteLine("Episode archive checks passed.");
    }
}
