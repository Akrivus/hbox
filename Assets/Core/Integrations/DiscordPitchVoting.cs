using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

public partial class DiscordBotService
{
    private sealed class PitchVoteSession
    {
        public string User, Guild, Application;
        public DateTimeOffset Expires;
        public (string Channel, string Id)[] Pitches;
    }

    private static readonly Dictionary<string, PitchVoteSession> pitchVoteSessions = new Dictionary<string, PitchVoteSession>();
    protected virtual DateTimeOffset VoteViewTime => DateTimeOffset.UtcNow;
    private static string VoteUser(JToken payload) => payload?["member"]?["user"]?.Value<string>("id") ?? payload?["user"]?.Value<string>("id");

    private async Task HandleVoteCommandAsync(JToken payload)
    {
        var user = VoteUser(payload);
        var guild = payload?.Value<string>("guild_id");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(guild) ||
            (slashCommandGuildIds.Length > 0 && !slashCommandGuildIds.Contains(guild)))
        {
            await PrivateReplyAsync(payload, "Use `/vote` in a server where HBOT is configured.");
            return;
        }
        var session = new PitchVoteSession
        {
            User = user, Guild = guild, Application = payload.Value<string>("application_id"),
            Expires = VoteViewTime.AddMinutes(15),
            Pitches = OpenPitches().Select(pitch => (pitch.channelKey, pitch.id)).ToArray()
        };
        var token = Guid.NewGuid().ToString("N");
        lock (pitchVoteSessions)
        {
            foreach (var expired in pitchVoteSessions.Where(pair => pair.Value.Expires <= VoteViewTime).Select(pair => pair.Key).ToArray())
                pitchVoteSessions.Remove(expired);
            pitchVoteSessions[token] = session;
        }
        var view = BuildPitchVoteView(token, session, 0, null);
        view["flags"] = 64;
        await RespondToInteractionAsync(payload, ChannelMessageWithSourceResponseType, view);
    }

    private IEnumerable<PitchCandidate> OpenPitches() => PitchCandidateStore.GetVoteableDiscordPitches()
        .Where(pitch => string.IsNullOrWhiteSpace(pitch.discordBotApplicationId) || pitch.discordBotApplicationId == applicationId);

    private async Task HandlePitchVoteComponentAsync(JToken payload)
    {
        var parts = payload?["data"]?.Value<string>("custom_id")?.Split(':');
        PitchVoteSession session = null;
        var index = -1;
        if (parts?.Length == 4 && parts[0] == "hboxvote" && int.TryParse(parts[3], out index))
            lock (pitchVoteSessions) pitchVoteSessions.TryGetValue(parts[1], out session);
        if (session == null || session.Expires <= VoteViewTime || session.User != VoteUser(payload) ||
            session.Guild != payload.Value<string>("guild_id") || session.Application != payload.Value<string>("application_id") ||
            (slashCommandGuildIds.Length > 0 && !slashCommandGuildIds.Contains(session.Guild)) ||
            index < 0 || index >= session.Pitches.Length)
        {
            await PrivateReplyAsync(payload, "This private vote view has expired or belongs to someone else. Run `/vote` again.");
            return;
        }
        var action = parts[2];
        string notice = null;
        var advance = false;
        if (action == "Up" || action == "Down" || action == "Clear" || action == "ClearUp" || action == "ClearDown")
        {
            var choice = action == "ClearUp" || action == "ClearDown" ? "Clear" : action;
            var target = session.Pitches[index];
            var candidate = OpenPitches().FirstOrDefault(pitch => pitch.channelKey == target.Channel && pitch.id == target.Id);
            if (candidate == null) notice = "That pitch is no longer open for voting.";
            else
            {
                var weight = participation.VoteWeight(session.Guild, session.User, payload["member"]);
                var accepted = reactionVotes.Select(candidate.discordChannelId, candidate.discordMessageId, session.User, choice, weight,
                    (up, down) => PitchCandidateStore.TryApplyVote(candidate.discordMessageId, candidate.discordChannelId, up, down,
                        "discord-private-vote", session.User, reactionVotes.GetUpvoters(candidate.discordChannelId, candidate.discordMessageId), requireOpen: true));
                notice = accepted ? (choice == "Clear" ? "Your vote was cleared." : "Your vote was recorded.") : "That pitch is no longer open for voting.";
                if (accepted && !PitchCandidateStore.IsOpenDiscordVote(candidate)) notice += " This pitch is now closed.";
                advance = accepted && choice != "Clear";
            }
        }
        else if (action != "Previous" && action != "Next" && action != "Refresh")
        {
            await PrivateReplyAsync(payload, "Unknown vote action. Run `/vote` again.");
            return;
        }
        // Updating the existing ephemeral message keeps navigation and receipts private.
        await RespondToInteractionAsync(payload, 7, BuildPitchVoteView(parts[1], session, index + (advance ? 1 : 0), notice));
    }

    private JObject BuildPitchVoteView(string token, PitchVoteSession session, int requested, string notice)
    {
        var live = OpenPitches().ToDictionary(pitch => (pitch.channelKey, pitch.id));
        var visible = session.Pitches.Select((key, index) => new { Key = key, Index = index }).Where(item => live.ContainsKey(item.Key)).ToArray();
        var view = new JObject
        {
            ["content"] = notice ?? "Only you can see this. Choose a pitch and click a vote button.",
            ["allowed_mentions"] = new JObject { ["parse"] = new JArray() },
            ["embeds"] = new JArray(), ["components"] = new JArray()
        };
        if (visible.Length == 0)
        {
            view["content"] = (notice == null ? "" : notice + " ") + "There are no open pitches in this view. Run `/vote` again to check for new pitches.";
            return view;
        }
        var selected = visible.FirstOrDefault(item => item.Index >= requested) ?? visible.Last();
        if (requested > visible.Last().Index) view["content"] = (notice ?? "") + " End of the open pitch queue.";
        var page = Array.IndexOf(visible, selected);
        var pitch = live[selected.Key];
        var votes = reactionVotes.GetVotes(pitch.discordChannelId, pitch.discordMessageId, session.User);
        view["content"] = view.Value<string>("content") + $"\nPitch {page + 1}/{visible.Length} · {pitch.context ?? pitch.channelKey} · Score {pitch.voteScore} (up {pitch.upVotes}, down {pitch.downVotes})";
        ((JArray)view["embeds"]).Add(JToken.FromObject(PitchDiscordPublisher.BuildEmbed(pitch)));
        JObject Button(string action, string label, int style, int index, bool disabled = false, string emoji = null)
        {
            var button = new JObject { ["type"] = 2, ["style"] = style,
                ["custom_id"] = $"hboxvote:{token}:{action}:{index}", ["disabled"] = disabled };
            if (label != null) button["label"] = label;
            if (emoji != null) button["emoji"] = new JObject { ["name"] = emoji };
            return button;
        }
        var rows = (JArray)view["components"];
        rows.Add(new JObject { ["type"] = 1, ["components"] = new JArray
        {
            Button("Previous", $"Previous ({page})", 2, visible[Math.Max(0, page - 1)].Index, page == 0),
            Button(votes.Up > 0 ? "ClearUp" : "Up", null, 3, selected.Index, emoji: votes.Up > 0 ? "✖" : ThumbsUpEmoji),
            Button(votes.Down > 0 ? "ClearDown" : "Down", null, 4, selected.Index, emoji: votes.Down > 0 ? "✖" : ThumbsDownEmoji),
            Button("Next", $"Next ({visible.Length - page - 1})", 2, visible[Math.Min(visible.Length - 1, page + 1)].Index, page == visible.Length - 1)
        } });
        return view;
    }
}
