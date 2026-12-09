# YouTube topic acknowledgments

`!topic <scene idea>` is the primary full-scene command. `!scene` remains an alias, along with `!idea`, `!episode`, `!pitch`, and their slash forms. Ordinary chatter still takes the short on-air reaction path. Topic requests still follow normal pitch evaluation, Discord voting, and approval.

Optional acknowledgments post **only in YouTube chat**, using the signed-in HBOX channel. For example:

> @Viewer Topic received for review. It still needs approval before it can become a scene.

To include the community invite, use the Discord slash command as an admin:

```text
/invite set:https://discord.gg/9yWdyk6ppE
```

The link is saved machine-wide beside the stream URL and survives restarts. It applies to future acknowledgments immediately, without `/refresh` or a rebuild. The corner link in the subtitle overlay and Polbots' VideoCall, UN Discord, Soccer Mode and Global Offense layouts also updates within about a second, displaying the shorter `discord.gg/<code>` form. Newly loaded layouts read the current invite when enabled. Until `/invite` is first configured, the authored overlay link remains visible. `/invite` privately shows the saved link to any user; admins can remove it with `/invite clear:true`, which also blanks the overlay link and stays blank after restarting. The command accepts HTTPS `discord.gg/<code>` and `discord.com/invite/<code>` links and stores the shorter `discord.gg` form. It saves an existing invite; it does not create an invite or verify its expiration/permissions.

With an invite saved, the acknowledgment is shortened to keep the complete link within YouTube's message limit:

> @Viewer Topic received for review; approval required. Join Discord: https://discord.gg/9yWdyk6ppE

Usage and paused-topic responses also include the saved invite. Existing receipts are never edited or reposted when the invite changes.

An empty command gets usage instructions. If pitching is disabled, the reply says topic suggestions are paused. These are fixed receipt messages, separate from generated on-air reactions. They do not confirm that a pitch has passed evaluation or been published. Natural-language scene requests are still eligible for pitching, but only explicit topic commands and their aliases get public receipt replies.

## One-time Google authorization

The existing API key continues to read chat. Writing chat requires OAuth authorization for the YouTube channel that should appear as HBOX; YouTube supplies that channel's name and avatar. The Discord webhook cannot provide that identity.

1. In [Google Cloud Console](https://console.cloud.google.com/), select the project where **YouTube Data API v3** is enabled. Configure the Google Auth Platform consent screen/audience. If the app is External and in Testing, add your Google account as a test user. Testing grants can expire; use an appropriate production consent setup for unattended operation, following Google's requirements shown in the console.
2. Under Google Auth Platform **Clients** (or APIs & Services → Credentials), create an **OAuth client ID** with application type **Desktop app**. Download its client JSON. It is different from an API key and from the final authorized-user credentials file.
3. Run this helper on a Windows computer with a browser, from the repository root:

   ```powershell
   .\Tools\AuthorizeYouTubeChat.ps1 -ClientSecretsPath 'C:\private\client_secret_download.json'
   ```

   The helper opens Google sign-in, uses a local loopback callback with PKCE, and requests `youtube.force-ssl`. This scope authorizes YouTube account writes; review Google's consent screen. Select the **HBOX YouTube channel**, including the correct Brand Account channel if applicable. The helper checks the authorized channel and prints its public channel ID. It saves `youtube-chat-oauth.json` containing a refresh token. It does **not** send a chat message.
4. Securely copy `youtube-chat-oauth.json` to the production HBOX directory beside `hbox.json`. Keep both downloaded client secrets and generated credentials private. Do not post their contents to chat or commit them. The standard filenames are ignored by git; custom paths still need private storage.
5. Add these fields to the existing `youtube` object in **hbox.json**, replacing the channel ID with the helper's output:

   ```json
   "EnableChatTopicReplies": true,
   "ChatReplyOAuthCredentialsPath": "youtube-chat-oauth.json",
   "ChatReplyChannelId": "UC_REPLACE_WITH_CHANNEL_ID",
   "ChatReplyMinimumIntervalSeconds": 30,
   "ChatReplyMaxAgeSeconds": 300,
   "ChatReplyDailyLimit": 25
   ```

   Relative credentials paths resolve from HBOX's working directory; an absolute path can be used instead. The existing `AccessToken` and `RefreshToken` upload fields are not used for chat replies. Enable `EnableChatIntake` and `EnableChatPitches` too if requests should become pitches.
6. Deploy the build with this feature, then use `/refresh` after configuring it. From a **different viewer account**, send `!topic <idea>` in the active stream's chat. HBOX's own channel is excluded from intake when `ChatReplyChannelId` is set, preventing acknowledgment loops. The dashboard's YouTube inbox reports reply setup, limits, sent count, and each message's receipt state separately from pitch/on-air status.

The refresh token renews access tokens automatically. If Google revokes or expires the grant, generate a new credentials file with the helper (use a new `-OutputPath` or move the previous file), replace the production file securely, and `/refresh`. The helper refuses to overwrite an existing file.

## Delivery behavior

- Replies are disabled by default. A reply setup error does not disable ordinary chat collection, Discord relay, pitching, or reactions. `/refresh` retries authorization after fixing setup.
- Only requests for the active video/live chat qualify. The service ignores archived messages received before it started and requests older than `ChatReplyMaxAgeSeconds`. Polling and authorization add latency; a reply is not immediate or guaranteed.
- There is a minimum interval between replies and a persisted daily attempt cap, resetting at midnight in Phoenix. Defaults are 30 seconds and 25 attempts. Requests waiting beyond the age limit expire. Outbound requests consume the Google project's quota independently of collection.
- Receipts are saved to `youtube-chat/topic-replies.json` **before** posting. If a send fails or its result is uncertain, that message remains `reserved` and is never automatically reposted, including after restart. This favors avoiding duplicates; an interrupted operation can lose its acknowledgment. `sent` means YouTube returned a matching receipt.
- `ChatReplyChannelId` is checked against the OAuth account before posting. Messages from this channel are excluded from capture, Discord relay, reactions, and pitching, even when replies are disabled. Clear the field if you later intend that channel's messages to be treated as viewer input.

References: [YouTube chat insertion and OAuth scopes](https://developers.google.com/youtube/data/reference/rest/v3/liveChatMessages/insert), [desktop OAuth setup](https://developers.google.com/identity/protocols/oauth2/native-app).
