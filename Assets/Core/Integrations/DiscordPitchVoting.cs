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
        public bool Replays;
        public DateTimeOffset Expires;
        public (string Channel, string Id)[] Items;
    }

    private sealed class PrivateVoteCard
    {
        public string Channel, Id, Context, LedgerChannel, LedgerMessage;
        public int Up, Down, Score;
        public PitchCandidate Pitch;
        public ReplayStatusRecord Replay;
    }

    private static readonly Dictionary<string, PitchVoteSession> pitchVoteSessions = new Dictionary<string, PitchVoteSession>();
    protected virtual DateTimeOffset VoteViewTime => DateTimeOffset.UtcNow;
    private static string VoteUser(JToken payload) => payload?["member"]?["user"]?.Value<string>("id") ?? payload?["user"]?.Value<string>("id");

    private async Task HandleVoteCommandAsync(JToken payload, bool replays = false)
    {
        var user = VoteUser(payload);
        var guild = payload?.Value<string>("guild_id");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(guild) ||
            (slashCommandGuildIds.Length > 0 && !slashCommandGuildIds.Contains(guild)))
        {
            await PrivateReplyAsync(payload, $"Use `/{(replays ? "rate" : "vote")}` in a server where HBOT is configured.");
            return;
        }
        var session = new PitchVoteSession
        {
            User = user, Guild = guild, Application = payload.Value<string>("application_id"),
            Expires = VoteViewTime.AddMinutes(15),
            Replays = replays,
            Items = GetPrivateVoteCards(replays).Select(card => (card.Channel, card.Id)).ToArray()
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

    private IEnumerable<PrivateVoteCard> GetPrivateVoteCards(bool replays)
    {
        if (replays)
            return FolderSource.GetReplayVotingCandidates().Where(replay => !string.IsNullOrWhiteSpace(replay.channelKey) && !string.IsNullOrWhiteSpace(replay.slug))
                .Select(replay => new PrivateVoteCard
                {
                    Channel = replay.channelKey, Id = replay.slug, Context = replay.context,
                    LedgerChannel = "replay:" + replay.channelKey, LedgerMessage = replay.slug,
                    Up = replay.upVotes, Down = replay.downVotes, Score = replay.voteScore, Replay = replay
                });
        return OpenPitches().Select(pitch => new PrivateVoteCard
        {
            Channel = pitch.channelKey, Id = pitch.id, Context = pitch.context,
            LedgerChannel = pitch.discordChannelId, LedgerMessage = pitch.discordMessageId,
            Up = pitch.upVotes, Down = pitch.downVotes, Score = pitch.voteScore, Pitch = pitch
        });
    }

    private void ImportReplayRating(PrivateVoteCard card, string user)
    {
        if (card.Replay != null) reactionVotes.ImportMessageVotes(card.Replay.discordChannelId, card.Replay.discordMessageId,
            card.LedgerChannel, card.LedgerMessage, user);
    }

    private async Task HandlePrivateVoteComponentAsync(JToken payload)
    {
        var parts = payload?["data"]?.Value<string>("custom_id")?.Split(':');
        PitchVoteSession session = null;
        var index = -1;
        if (parts?.Length == 4 && (parts[0] == "hboxvote" || parts[0] == "hboxrate") && int.TryParse(parts[3], out index))
            lock (pitchVoteSessions) pitchVoteSessions.TryGetValue(parts[1], out session);
        if (session == null || session.Expires <= VoteViewTime || session.User != VoteUser(payload) ||
            session.Guild != payload.Value<string>("guild_id") || session.Application != payload.Value<string>("application_id") ||
            (slashCommandGuildIds.Length > 0 && !slashCommandGuildIds.Contains(session.Guild)) ||
            (session.Replays ? "hboxrate" : "hboxvote") != parts[0] || index < 0 || index >= session.Items.Length)
        {
            var command = parts?.FirstOrDefault() == "hboxrate" ? "rate" : "vote";
            await PrivateReplyAsync(payload, $"This private vote view has expired or belongs to someone else. Run `/{command}` again.");
            return;
        }
        var action = parts[2];
        string notice = null;
        var advance = false;
        if (action == "Up" || action == "Down" || action == "Clear" || action == "ClearUp" || action == "ClearDown")
        {
            var choice = action == "ClearUp" || action == "ClearDown" ? "Clear" : action;
            var target = session.Items[index];
            var card = GetPrivateVoteCards(session.Replays).FirstOrDefault(candidate => candidate.Channel == target.Channel && candidate.Id == target.Id);
            var unavailable = session.Replays ? "That replay is no longer available for rating." : "That pitch is no longer open for voting.";
            if (card == null) notice = unavailable;
            else
            {
                ImportReplayRating(card, session.User);
                var weight = participation.VoteWeight(session.Guild, session.User, payload["member"]);
                var accepted = reactionVotes.Select(card.LedgerChannel, card.LedgerMessage, session.User, choice, weight,
                    (up, down) => session.Replays
                        ? FolderSource.ApplyReplayRating(card.Channel, card.Id, up, down) != null
                        : PitchCandidateStore.TryApplyVote(card.Pitch.discordMessageId, card.Pitch.discordChannelId, up, down,
                            "discord-private-vote", session.User, reactionVotes.GetUpvoters(card.LedgerChannel, card.LedgerMessage), requireOpen: true));
                var noun = session.Replays ? "rating" : "vote";
                notice = accepted ? (choice == "Clear" ? $"Your {noun} was cleared." : $"Your {noun} was recorded.") : unavailable;
                if (accepted && !session.Replays && !PitchCandidateStore.IsOpenDiscordVote(card.Pitch)) notice += " This pitch is now closed.";
                advance = accepted && choice != "Clear";
            }
        }
        else if (action != "Previous" && action != "Next" && action != "Refresh")
        {
            await PrivateReplyAsync(payload, $"Unknown vote action. Run `/{(session.Replays ? "rate" : "vote")}` again.");
            return;
        }
        // Updating the existing ephemeral message keeps navigation and receipts private.
        await RespondToInteractionAsync(payload, 7, BuildPitchVoteView(parts[1], session, index + (advance ? 1 : 0), notice));
    }

    private JObject BuildPitchVoteView(string token, PitchVoteSession session, int requested, string notice)
    {
        var live = GetPrivateVoteCards(session.Replays).ToDictionary(card => (card.Channel, card.Id));
        var visible = session.Items.Select((key, index) => new { Key = key, Index = index }).Where(item => live.ContainsKey(item.Key)).ToArray();
        var command = session.Replays ? "rate" : "vote";
        var view = new JObject
        {
            ["content"] = notice ?? (session.Replays ? "Only you can see this. Rate episodes to influence what plays again." : "Only you can see this. Choose a pitch and click a vote button."),
            ["allowed_mentions"] = new JObject { ["parse"] = new JArray() },
            ["embeds"] = new JArray(), ["components"] = new JArray()
        };
        if (visible.Length == 0)
        {
            view["content"] = (notice == null ? "" : notice + " ") + (session.Replays
                ? "There are no available replays in this view. Run `/rate` again to check for episodes."
                : "There are no open pitches in this view. Run `/vote` again to check for new pitches.");
            return view;
        }
        var selected = visible.FirstOrDefault(item => item.Index >= requested) ?? visible.Last();
        if (requested > visible.Last().Index) view["content"] = (notice ?? "") + (session.Replays ? " End of the replay queue." : " End of the open pitch queue.");
        var page = Array.IndexOf(visible, selected);
        var card = live[selected.Key];
        ImportReplayRating(card, session.User);
        var votes = reactionVotes.GetVotes(card.LedgerChannel, card.LedgerMessage, session.User);
        view["content"] = view.Value<string>("content") + $"\n{(session.Replays ? "Replay" : "Pitch")} {page + 1}/{visible.Length} · {card.Context ?? card.Channel} · Score {card.Score} (up {card.Up}, down {card.Down})";
        ((JArray)view["embeds"]).Add(session.Replays ? BuildReplayRatingEmbed(card.Replay, session.Guild) : JToken.FromObject(PitchDiscordPublisher.BuildEmbed(card.Pitch)));
        JObject Button(string action, string label, int style, int index, bool disabled = false, string emoji = null)
        {
            var button = new JObject { ["type"] = 2, ["style"] = style,
                ["custom_id"] = $"hbox{command}:{token}:{action}:{index}", ["disabled"] = disabled };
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

    private static JObject BuildReplayRatingEmbed(ReplayStatusRecord replay, string guild)
    {
        var title = string.IsNullOrWhiteSpace(replay.title) ? replay.slug : replay.title;
        var description = string.IsNullOrWhiteSpace(replay.synopsis) ? "Would you like to see this episode again?" : replay.synopsis;
        var embed = new JObject
        {
            ["title"] = title.Substring(0, Math.Min(title.Length, 256)),
            ["description"] = description.Substring(0, Math.Min(description.Length, 4000)),
            ["fields"] = new JArray
            {
                new JObject { ["name"] = "Replays", ["value"] = replay.timesReplayed.ToString(), ["inline"] = true },
                new JObject { ["name"] = "Availability", ["value"] = replay.eligibleNow ? "Ready for replay" : "Waiting for replay cooldown", ["inline"] = true }
            }
        };
        if (!string.IsNullOrWhiteSpace(replay.discordChannelId) && !string.IsNullOrWhiteSpace(replay.discordMessageId))
            embed["url"] = $"https://discord.com/channels/{guild}/{replay.discordChannelId}/{replay.discordMessageId}";
        return embed;
    }
}
