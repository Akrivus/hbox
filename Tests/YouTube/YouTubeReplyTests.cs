using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

public static class YouTubeReplyTests
{
    private static int checks;
    private const string Channel = "UCaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly string Root = Path.GetFullPath("Temp/YouTubeTests/replies-" + Guid.NewGuid().ToString("N"));
    private static void Check(bool ok, string label) { if (!ok) throw new Exception(label); checks++; }
    private static YouTubeConfigs Config() => new YouTubeConfigs { EnableChatIntake = true, EnableChatPitches = true,
        EnableChatTopicReplies = true, ChatReplyChannelId = Channel };
    private static YouTubeChatMessage Message(DateTimeOffset now, string id = "request", string text = "!topic Honduras hosts a summit") =>
        new YouTubeChatMessage { id = id, videoId = "video", liveChatId = "chat", authorChannelId = "viewer",
            authorName = "@Viewer", text = text, publishedAt = now.ToString("O"), receivedAtUtc = now };
    private sealed class Fake : IYouTubeChatReplyClient
    {
        public int Prepared, Sent;
        public string LastText;
        public bool FailPrepare, FailSend;
        public TaskCompletionSource<bool> Wait;
        public async Task PrepareAsync(YouTubeConfigs c, CancellationToken token) { Prepared++; if (Wait != null) await Wait.Task;
            if (FailPrepare) throw new YouTubeChatReplyException("invalid_grant"); }
        public Task<string> SendAsync(string chat, string text, CancellationToken token) { Sent++; LastText = text;
            if (FailSend) throw new IOException("secret-response-must-not-be-exposed"); return Task.FromResult("reply-" + Sent); }
        public void Reset() { }
    }
    public static async Task Run()
    {
        Directory.CreateDirectory(Root);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var config = Config(); var fake = new Fake(); var path = Path.Combine(Root, "receipts.json");
        var replies = new YouTubeTopicReplies(path, fake, () => now);
        var msg = Message(now);
        foreach (var command in new[] { "!topic", "!TOPIC: premise", "/topic premise", "!scene premise", "!idea premise", "!episode premise", "!pitch premise", "topic: premise" })
            Check(ChatIntentRouter.IsTopicCommand(command), "Canonical and compatibility topic commands recognized");
        foreach (var ordinary in new[] { "hi", "!topics foo", "!react !topic foo", "make a scene about a summit" })
            Check(!ChatIntentRouter.IsTopicCommand(ordinary), "Only commands get public acknowledgments");
        Check(ChatIntentRouter.Classify(msg.text) == ChatMessageIntent.Scene && ChatIntentRouter.Content(msg.text) == "Honduras hosts a summit", "!topic goes through normal scene routing");
        Check(YouTubeTopicReplies.ReplyText(msg, true) == "@Viewer Topic received for review. It still needs approval before it can become a scene.", "Acknowledgment is receipt, not approval");
        Check(YouTubeTopicReplies.ReplyText(msg, false).Contains("paused"), "Paused pitching accurately disclosed");
        Check(YouTubeTopicReplies.ReplyText(Message(now, text: "!topic"), true).Contains("Use !topic"), "Empty command gets usage");
        var unsafeName = Message(now, text: "!topic " + new string('z', 500)); unsafeName.authorName = "@@" + new string('a', 100) + "\n<evil>";
        var safeText = YouTubeTopicReplies.ReplyText(unsafeName, true);
        Check(safeText.Length <= 200 && !safeText.Contains("<") && !safeText.Contains("\n") && !safeText.Contains("zzz"), "Bounded safe reply without echoing topic content");
        const string invite = "https://discord.gg/9yWdyk6ppE";
        Check(YouTubeTopicReplies.ReplyText(msg, true, invite) == "@Viewer Topic received for review; approval required. Join Discord: " + invite,
            "Acknowledgment contains the saved invite and still requires approval");
        foreach (var enabled in new[] { true, false })
            foreach (var content in new[] { "!topic", "!topic a very long scene" })
            {
                var maximal = Message(now, text: content); maximal.authorName = new string('a', 100);
                var longestInvite = "https://discord.gg/" + new string('x', 64);
                var withInvite = YouTubeTopicReplies.ReplyText(maximal, enabled, longestInvite);
                Check(withInvite.Length <= 200 && withInvite.EndsWith(longestInvite), "Maximum supported invite and viewer name fit without clipping the URL");
            }
        config.EnableChatTopicReplies = false;
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Prepared == 0 && fake.Sent == 0, "Replies opt-in");
        config.EnableChatTopicReplies = true; config.ChatReplyChannelId = "bad";
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Prepared == 0 && replies.Status.Contains("ChatReplyChannelId"), "Reply configuration errors isolated and visible");
        // Reply validation is independent of read/relay validation.
        config.EnableChatIntake = false; config.ValidateChatIntake(); checks++;
        config = Config(); replies.Reset();
        var old = Message(now.AddSeconds(-1), "old"); var chatter = Message(now, "chatter", "hey!");
        var other = Message(now, "other"); other.liveChatId = "other-chat";
        var own = Message(now, "own"); own.authorChannelId = Channel;
        await replies.ProcessAsync(config, "video", "chat", new[] { old, chatter, other, own }, default);
        Check(fake.Sent == 0, "No startup backlog, ordinary chatter, other chat or self replies");
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 1 && replies.SentCount == 1 && replies.Outcome(msg) == "sent", "Send and save receipt");
        now = now.AddSeconds(31);
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 1, "Never acknowledge a message twice");
        replies = new YouTubeTopicReplies(path, fake, () => now);
        msg.receivedAtUtc = now; // Also exercise the durable receipt rather than only startup filtering.
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 1 && replies.Outcome(msg) == "sent", "Receipts survive restart");
        var second = Message(now, "second");
        await replies.ProcessAsync(config, "video", "chat", new[] { second }, default, invite);
        Check(fake.Sent == 2 && fake.LastText.EndsWith(invite), "Fresh request acknowledged with the current saved invite");
        var third = Message(now, "third");
        await replies.ProcessAsync(config, "video", "chat", new[] { third }, default);
        Check(fake.Sent == 2 && replies.Status.Contains("rate limit"), "Enforce minimum interval");
        now = now.AddSeconds(31); config.ChatReplyDailyLimit = 2;
        await replies.ProcessAsync(config, "video", "chat", new[] { third }, default);
        Check(fake.Sent == 2 && replies.Status.Contains("Daily"), "Daily attempt cap persists");
        now = new DateTimeOffset(2026, 12, 9, 6, 59, 59, TimeSpan.Zero);
        await replies.ProcessAsync(config, "video", "chat", new[] { Message(now, "midnight-before") }, default);
        Check(fake.Sent == 2, "Day cap uses Phoenix midnight");
        now = now.AddSeconds(1);
        await replies.ProcessAsync(config, "video", "chat", new[] { Message(now, "midnight-after") }, default);
        Check(fake.Sent == 3, "Daily budget resets at Phoenix midnight");
        now = now.AddSeconds(31);
        var expired = Message(now, "expired"); expired.publishedAt = now.AddMinutes(-10).ToString("O");
        await replies.ProcessAsync(config, "video", "chat", new[] { expired }, default);
        Check(fake.Sent == 3, "Old published messages do not get a late acknowledgment");

        fake = new Fake { FailSend = true }; path = Path.Combine(Root, "uncertain.json");
        replies = new YouTubeTopicReplies(path, fake, () => now); msg = Message(now);
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 1 && replies.Outcome(msg) == "reserved" && !replies.Status.Contains("secret-response"), "Ambiguous send durably reserved with sanitized diagnostic");
        replies = new YouTubeTopicReplies(path, fake, () => now); now = now.AddMinutes(1);
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 1, "Restart never retries uncertain outbound write");
        fake = new Fake { FailPrepare = true }; replies = new YouTubeTopicReplies(Path.Combine(Root, "setup.json"), fake, () => now); msg = Message(now);
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 0 && replies.Outcome(msg) == "not replied", "Read-only authorization failure does not reserve request");
        fake.FailPrepare = false; replies.Reset();
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Sent == 1, "Refresh retries authorization safely");
        fake = new Fake { Wait = new TaskCompletionSource<bool>() }; replies = new YouTubeTopicReplies(Path.Combine(Root, "parallel.json"), fake, () => now);
        msg = Message(now);
        var first = replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        await replies.ProcessAsync(config, "video", "chat", new[] { msg }, default);
        Check(fake.Prepared == 1, "Concurrent updates cannot double reserve or send");
        fake.Wait.SetResult(true); await first; Check(fake.Sent == 1, "Single concurrent acknowledgment");
        await TransportTests();
        var store = new YouTubeChatStore(Path.Combine(Root, "archive"));
        var page = JObject.Parse("{items:[{id:'bot',snippet:{type:'textMessageEvent',textMessageDetails:{messageText:'ack'}},authorDetails:{channelId:'" + Channel + "'}},{id:'human',snippet:{type:'textMessageEvent',textMessageDetails:{messageText:'!topic hi'}},authorDetails:{channelId:'viewer'}}]}");
        Check(store.Capture("video", "chat", page, now, Channel) == 1 && store.Count == 1 && store.Recent()[0].id == "human", "Bot messages never enter archive or Discord relay");
        Console.WriteLine("YouTube topic replies: " + checks + " checks passed.");
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Refreshes, Verifications, Posts;
        public bool Mismatch, Denied, InvalidReceipt;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            if (req.RequestUri.Host == "oauth2.googleapis.com") {
                Refreshes++; var form = await req.Content.ReadAsStringAsync();
                Check(form.Contains("grant_type=refresh_token") && form.Contains("refresh_token=test-refresh"), "Refresh token grant form");
                if (Denied) return Response("{error:'invalid_grant',error_description:'SECRET raw error'}", HttpStatusCode.BadRequest);
                return Response("{access_token:'test-access',expires_in:3600}");
            }
            Check(req.Headers.Authorization?.ToString() == "Bearer test-access" && !req.RequestUri.Query.Contains("key="), "OAuth bearer header, no API key");
            if (req.Method == HttpMethod.Get) {
                Verifications++; Check(req.RequestUri.AbsolutePath.EndsWith("/channels") && req.RequestUri.Query.Contains("mine=true"), "Verify actual signed-in YouTube channel");
                return Response("{items:[{id:'" + (Mismatch ? "other-channel" : Channel) + "'}]}");
            }
            Posts++; var body = JObject.Parse(await req.Content.ReadAsStringAsync());
            Check(req.RequestUri.AbsolutePath == "/youtube/v3/liveChat/messages" && (string)body["snippet"]["liveChatId"] == "chat"
                && (string)body["snippet"]["type"] == "textMessageEvent" && (string)body["snippet"]["textMessageDetails"]["messageText"] == "test reply", "Insert route and exact public message payload");
            return Response(InvalidReceipt ? "{id:'reply',snippet:{liveChatId:'wrong'}}" : "{id:'reply',snippet:{liveChatId:'chat'}}");
        }
        private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK) => new HttpResponseMessage(status) { Content = new StringContent(body) };
    }
    private static async Task TransportTests()
    {
        var c = Config(); c.ChatReplyOAuthCredentialsPath = Path.Combine(Root, "private.json");
        File.WriteAllText(c.ChatReplyOAuthCredentialsPath, "{type:'authorized_user',client_id:'test-client',client_secret:'test-secret',refresh_token:'test-refresh'}");
        var handler = new Handler(); using var client = new YouTubeChatReplyClient(handler);
        await client.PrepareAsync(c, default); await client.PrepareAsync(c, default);
        Check(handler.Refreshes == 1 && handler.Verifications == 1, "Cache refreshed token with verified identity");
        Check(await client.SendAsync("chat", "test reply", default) == "reply" && handler.Posts == 1, "Match reply receipt");
        handler.InvalidReceipt = true;
        try { await client.SendAsync("chat", "test reply", default); throw new Exception("Expected mismatch failure"); }
        catch (YouTubeChatReplyException e) { Check(e.Reason.Contains("matching reply"), "Mismatched destination receipt treated as uncertain"); }
        client.Reset(); handler.Mismatch = true;
        try { await client.PrepareAsync(c, default); throw new Exception("Expected account mismatch"); }
        catch (YouTubeChatReplyException e) { Check(e.Reason.Contains("does not match"), "Wrong authorized channel rejected"); }
        var posts = handler.Posts;
        try { await client.SendAsync("chat", "test reply", default); throw new Exception("Expected unverified failure"); }
        catch (YouTubeChatReplyException) { Check(handler.Posts == posts, "Never post with unverified identity"); }
        handler.Mismatch = false; handler.Denied = true;
        try { await client.PrepareAsync(c, default); throw new Exception("Expected OAuth denial"); }
        catch (YouTubeChatReplyException e) { Check(e.Reason == "invalid_grant" && !e.Message.Contains("SECRET"), "Do not expose raw OAuth response or credentials"); }
        File.WriteAllText(c.ChatReplyOAuthCredentialsPath, "bad SECRET credentials");
        try { await client.PrepareAsync(c, default); throw new Exception("Expected malformed file failure"); }
        catch (YouTubeChatReplyException e) { Check(!e.Message.Contains("SECRET"), "Malformed private file errors sanitized"); }
    }
}
