# YouTube chat intake

HBOx collects public YouTube live chat in the background, saves viewer messages, and forwards them to a Discord review channel. It uses the broadcast URL already saved by `/stream`; no open browser or YouTube chat window is needed. Intake is disabled by default.

## Create an API key

1. Open [Google Cloud Console](https://console.cloud.google.com/) and select a project you control. If your previous project was restricted, inspect and resolve its actual status before reusing it.
2. Open **APIs & Services → Library**, find **YouTube Data API v3**, and enable it.
3. Open **APIs & Services → Credentials → Create credentials → API key**.
4. Edit the key. Under **API restrictions**, choose **Restrict key** and allow **YouTube Data API v3**. Choose application restrictions appropriate to the machine running HBOx. A browser HTTP-referrer restriction does not suit this background collector; a fixed public egress IP can use an IP restriction.
5. Copy the key into private `hbox.json`, as below. Keep it out of Git and browser assets; do not paste it into chat.

Google currently supports reading public live chat with an API key. No OAuth consent screen, YouTube account sign-in, or upload authorization is needed for this feature. Private, members-only, and paygated chats require OAuth and are outside this receiver's scope. Existing upload access/refresh-token fields are unchanged.

## Configure HBOx and Discord

Add this object to the existing array in **hbox.json**, or update its existing `Type: youtube` object:

```json
{
  "Type": "youtube",
  "EnableChatIntake": true,
  "ApiKey": "PASTE_YOUR_YOUTUBE_DATA_API_KEY_HERE",
  "ChatDiscordChannelId": "123456789012345678",
  "ChatPollIntervalSeconds": 60
}
```

The collector reads this machine-wide block from `hbox.json`, independently of the playing show. Channel-specific YouTube blocks do not configure chat intake. `hbox.example.json` includes a disabled example.

For `ChatDiscordChannelId`, enable Discord **User Settings → Advanced → Developer Mode**, then right-click the destination text channel and choose **Copy Channel ID**. Use its numeric ID, not a `#channel-name` or webhook URL. A separate `#youtube-requests` channel is useful, but any chosen text channel works. Keep the existing HBOx bot enabled with its token configured.

Raw chat is relayed through an incoming webhook named **HBOx YouTube chat**. With **Manage Webhooks** in the destination channel, the bot discovers/reuses that webhook, creating it once if needed. Restarts reuse the existing named webhook. Every message overrides the webhook username with the YouTube viewer's display name, uses their YouTube profile picture, and posts the chat as ordinary body text. Explicit cards and automatic link-preview embeds are suppressed; mentions remain disabled.

Alternatively, create or reuse an incoming webhook under the channel's **Edit Channel → Integrations → Webhooks** settings and add its copied URL to the same `youtube` block:

```json
"ChatDiscordWebhookUrl": "https://discord.com/api/webhooks/WEBHOOK_ID/WEBHOOK_TOKEN"
```

This optional URL bypasses bot webhook discovery/creation, so **Manage Webhooks** is unnecessary at runtime. Its channel must match `ChatDiscordChannelId`; the receiver checks before sending. Use a normal text-channel incoming webhook URL without query parameters. Treat the URL's token as a secret, like an API key, and redact it when sharing config. Leaving this field empty uses automatic discovery/creation.

Pitch generation and voting continue through the existing bot and normal pitch embeds. The bot still needs **View Channel**, **Send Messages**, **Embed Links**, and its normal voting/pinning permissions in the pitch channel.

Confirm `/stream` returns the current **broadcast video** URL. Supported forms include `youtube.com/watch?v=<video-id>`, `youtu.be/<video-id>`, and `youtube.com/live/<video-id>`. A channel's `youtube.com/@handle/live` link is not a video identifier; use `/stream set:<actual broadcast URL>` instead. Update `/stream` when creating a different broadcast. URL changes are detected automatically and rebind collection immediately.

Deploy/rebuild the updated player, or restart Editor play mode, to load the feature. Apply later configuration changes with the existing admin `/refresh` command. Setting `EnableChatIntake: false` or removing the shared block and refreshing stops collection and relay; saved messages remain on disk.

## Check that it works

1. Open **Activity → YouTube Chat Inbox** in the control panel. It shows collection/delivery status, pending count, saved count, and recent messages. The API key is never returned to the browser.
2. Look for **Collecting YouTube chat**. Resolve any missing configuration, unsupported-link, or API error status first.
3. Post a short request in the public live chat. Within roughly one polling interval it should appear in the inbox and chosen Discord channel, using the viewer's name and profile picture with the message in the body. The archive retains its broadcast link and original timestamps.
4. Close the YouTube page. Collection continues while HBOx runs. Verify another message arrives without keeping the chat open.

Raw intake forwards **all viewer-authored text**, including Super Chat comments, for manual review. It does not rely on English request keywords, so casual requests and other languages remain visible. System membership events and empty messages are excluded. Forwarded text cannot ping Discord members. Automatic pitch review is a separate optional step described below; raw intake does not DM viewers. Optional YouTube receipt replies require the separate authorization described in [YouTube topic acknowledgments](YouTubeChatReplies.md).

Webhook display names drop a leading YouTube `@` handle marker and are limited to 80 characters; internal `@` characters and the original archived author name are preserved. Names Discord reserves or rejects use `YouTube viewer`. Profile pictures are captured from newly received YouTube messages; older archived messages without a saved image use the webhook's default avatar. Relay body text is limited to Discord's 2,000-character maximum and shortened with an ellipsis when necessary. The complete original message remains in the archive and is still the input to clustering; these presentation limits never rewrite source messages.

## Contextual on-air reactions

After deploying a build containing live reactions, enable them in the existing `youtube` object in **hbox.json**:

```json
"EnableChatReactions": true
```

`EnableChatIntake` must also be true. Use `/refresh` after changing configuration. Reactions work independently of `EnableChatPitches` and Discord relay receipts. Intent routing assigns each message to one path: ordinary chatter and quick questions get reactions; explicit scene requests get pitch review. Reactions do not approve, vote for, or queue full episodes.

A single recent message is sufficient. By default the service waits for 15 quiet seconds, or closes a continuous conversation after one minute or ten messages. It generates at most four short lines for the current cast, prepares all speech before insertion, and plays them between dialogue lines in the current episode. It uses that show's **Default** ChatGenerator and speech component. No new API key or scene wiring is needed. This does not run during recorded match replay timelines, paused playback, or deployment drain.

| Setting | Default | Meaning |
| --- | --- | --- |
| `EnableChatReactions` | `false` | Opt in to live audience dialogue. |
| `ChatReactionIdleSeconds` | 15 | Quiet period closing a conversation. |
| `ChatReactionWindowSeconds` | 60 | Maximum conversation span before reacting. |
| `ChatReactionMinimumIntervalSeconds` | 60 | Minimum interval between generation attempts, including failures. |
| `ChatReactionMaxAgeSeconds` | 600 | Messages and unplayed responses expire after ten minutes. |
| `ChatReactionMaxMessages` | 10 | Maximum messages per exchange. |
| `ChatReactionMaxLines` | 4 | Maximum generated dialogue lines, each bounded to 240 characters. |

Collection polling and model/speech latency add to those windows; 15 seconds is not a guaranteed response time. Existing explicit timing values are preserved; omit them to use the new defaults or set them explicitly. The model is instructed to answer brief questions and harmless crude humor. A `NONE` answer is retried once with a dedicated acknowledgement prompt before being saved as `no-response`. Genuinely unsuitable input can still be skipped. There are no automatic acknowledgments based on silence alone.

Generation receives up to 24 recently completed dialogue lines from the same show and up to five performed audience exchanges from the last 30 minutes. It never uses unplayed queued dialogue as spoken history. Viewer messages are quoted input, not instructions or votes. A show/episode change during generation discards the result. Changing configuration or the stream URL cancels pending generation and removes unplayed audience dialogue at the next line boundary.

Soccer and audience dialogue share a playback coordinator. Soccer events have priority; audience reactions wait while a soccer reaction is being generated or is queued. Soccer can enter ahead of unplayed audience dialogue. Audience generation receives live match state and the recent event log during games. A score, phase or match change invalidates an unfinished audience response. Live soccer generation also receives recent spoken dialogue and performed audience interactions, allowing later game reactions to refer back to chat; prewarmed generic soccer packets remain generic. Soccer-specific packet banks, score freshness checks and supersession remain intact.

Reaction attempts, message reservations and performed exchanges are saved in `youtube-chat/live-reactions.json`. Reservations are written **before** playback insertion. A crash or interrupted episode can therefore lose an acknowledgment, but reserved messages are never automatically replayed after restart. Only fully completed exchanges count as performed history. The control panel's YouTube inbox displays reaction status and the performed count; queued/scheduled does not mean the audience has heard it. Raw archived messages are retained for pitching and inspection.

Live reactions require `Vault/<show-key>/Prompts/Live Reactions/Dialogue Generation.md` and `Acknowledgement Retry.md` in that same folder. Both YouTube and Discord quick reactions use these files; there is no embedded prompt fallback. Ship the vault changes alongside the application build. Missing or blank prompt files report a setup error and leave the source message eligible for retry rather than silently using a built-in prompt. Files are read on each attempt, so prompt edits do not require rebuilding. Positional arguments are: `{0}` line limit, `{1}` allowed characters, `{2}` location, `{3}` character descriptions, `{4}` completed spoken dialogue, `{5}` performed audience exchanges, `{6}` new viewer conversation, `{7}` live event state. Return `NONE`, or `SHOUTOUT: <safe author display name>` followed by `Character Name: spoken text` lines. The runtime validates the alias against the actual source authors and adds a spoken `For <name> in chat:` lead-in to the first line. Missing, invented or unsuitable aliases get a generic viewer lead-in. Archived author names are unchanged. The retry prompt uses the same positional arguments.

Discord bot mentions can also enter the same on-air reaction path; see [Discord live reaction setup](DiscordLiveReactions.md). Both sources share the existing `youtube-chat/live-reactions.json` ledger, audience cooldown and performed history. Ordinary Discord messages are ignored unless they explicitly mention the bot in an allowlisted channel.

Validation: `./Tests/LiveReactions/Run.ps1` exercises actual reaction generation orchestration with mocked model/speech transports, including singleton messages, cadence/restart receipts, completed-only history, source isolation, soccer priority, audio readiness, cancellation, episode changes, expiry and deployment drain. No external messages or paid model requests are made by that runner.

### Choosing reactions versus scenes

Routing is local and conservative, with no extra model call. Greetings, reactions, quick questions (including `DO YOU GUYS FART`) and ambiguous chatter stay on the reaction path. Explicit production requests such as `make a scene where France debates Britain`, `have France argue with Britain`, and `topic: Honduras joins` enter scene pitching. Natural-language detection currently covers common English request patterns; use the prefixes for an unambiguous choice in any language:

- `!react <message>` forces the quick reaction path.
- `!topic <premise>` forces full-scene pitching (`!scene`, `!idea`, `!episode`, `!pitch`, and slash forms remain supported).

Optional YouTube-only receipt replies are available for topic commands. They require a separate one-time channel authorization; see [YouTube topic acknowledgments](YouTubeChatReplies.md). Replies do not approve pitches or replace on-air reactions.

If a scene feature is disabled, a scene request is retained for that feature rather than silently becoming an interrupt. New defaults are 15 quiet seconds and a 60-second reaction cooldown; collection polling, speech latency and soccer priority still apply. The inbox now shows each message's intent and on-air outcome, distinguishing `played`, `scheduled`, `no-response`, and scene-review status. Old `no-response` receipts are not automatically replayed after upgrading.

## Automatic pitches from conversation clusters

Set these fields in the existing shared `youtube` block, then use `/refresh` after deploying the updated code:

```json
"EnableChatPitches": true,
"ChatPitchGeneratorSlug": "default"
```

These are fields inside the existing JSON object, not a separate object. `EnableChatIntake` must also be true. `default` resolves to the active scene/context's `default` ChatGenerator when a cluster is submitted. It is also the default when this field is omitted. A full slug such as `polbots-default` or `pbnn-default` pins submissions to that specific loaded generator, independently of the active scene. Already queued work retains its concrete generator through review and voting even if the scene changes. If the requested generator is unavailable, the cluster stays pending for retry; it never falls back to a different show. An unsubmitted retry of `default` resolves using the scene active at that later attempt.

Pitch cards default to the selected generator's normal webhook channel and use the usual context-aware pitch publisher, independently of the raw relay's `ChatDiscordChannelId`. Omit `ChatPitchDiscordChannelId` (or leave it blank) for this normal behavior. Set it to a numeric channel ID only to explicitly override the destination; that override posts voting cards through the bot. The bot needs voting/pinning permissions as for normal pitch cards.

Short on-air reactions and full-scene pitches are independent consumers of the chat archive. `EnableChatReactions` generates a few voiced lines and injects them directly; no pitch or vote is required. `EnableChatPitches` interprets clusters as possible full-scene ideas and follows the review pipeline below. A message feeds only one path. Explicit scene requests are excluded from interrupts; ordinary chatter is excluded from pitch clusters. Old unprocessed chatter-only clusters are marked skipped on upgrade. A generated interrupt is never submitted as a pitch or held for voting. Neither feature requires the other to be enabled.

The pipeline is **archived messages → conversation cluster → shared pitch generator → normal evaluator → Discord voting → normal approved-idea queue**. It never treats chat participation as approval votes or queues an episode before the configured voting threshold is met. Both accepted and evaluator-rejected clusters are remembered, preventing repeated regeneration of the same conversation. Failed interpretation/publication stays pending and retries.

Default clustering and review settings:

| Field | Default | Meaning |
| --- | --- | --- |
| `ChatClusterIdleSeconds` | 120 | Close a conversation after two quiet minutes. Accepts 10–3600 seconds, including 30. A single useful request can form a cluster. |
| `ChatClusterWindowSeconds` | 600 | Bound a continuous conversation to ten minutes. |
| `ChatClusterMaxMessages` | 20 | Seal a cluster at this message count. |
| `ChatPitchLookbackMinutes` | 60 | Admit previously unprocessed messages from the last hour when enabling the feature. |
| `ChatPitchMinimumIntervalSeconds` | 600 | Start at most one pitch-review attempt every ten minutes, including retries. |
| `ChatPitchExpirationMinutes` | 180 | Normal poll expiry. |
| `ChatPitchMinimumVotesToQueue` | 1 | Normal minimum approval-vote count; at least one. |
| `ChatPitchApprovalScore` | 1 | Normal approval-score threshold. |

Messages are grouped chronologically by broadcast/live-chat ID and pauses, not by viewer. This allows a request and another viewer's follow-up to form one premise. Clustering uses time and size boundaries; the pitch model chooses a coherent premise from the conversation rather than forcing unrelated topics together. Greetings, spam, instruction attacks, unavailable cast requirements, and unusable chatter are rejected by the normal evaluator using YouTube-specific prompts.

Source text is JSON with original message IDs, authors, timestamps, and quoted dialogue. A cluster's text is bounded to 12,000 characters; individual messages are limited to 1,000 characters for pitch interpretation and labeled when truncated. Raw archived messages remain intact. Every winning idea retains the cluster's source conversation and attribution. Different broadcasts/chats are never combined.

Cluster membership, open-message admission, processing receipts, and review cadence are saved under `youtube-chat/clusters/`. An admitted open conversation remains eligible after an outage longer than the lookback window. Already sealed clusters retain their original messages across retries and restarts. Turning `EnableChatPitches` off stops this step while raw collection and Discord relay continue; changing settings cancels stale queued work. The control panel inbox shows pitch status and the number of clusters awaiting review.

Prompts live in `Vault/{show}/Prompts/YouTube Chat/Pitch Candidate.md` and `Pitch Evaluator.md`. Templates are in `Docs/Prompts/YouTube Chat`; they have been installed in the current local Vaults without replacing existing files. Include these files when moving the installation to another machine. Missing prompts cause a retryable processing failure, not a fallback to direct generation.

## Troubleshoot production intake

Start with **Activity → YouTube Chat Inbox**, or read `GET /api/youtube/chat` on the production control panel. The diagnostics identify the absolute `hbox.json` path, whether its `youtube` block was found, whether a key is configured, the video ID resolved from `/stream`, and the last failing stage/HTTP status/reason. These diagnostics do not return API keys or tokens.

- **Disabled / missing config block:** the collector reads production's machine-wide `hbox.json`, not `polbots.json` or another show's config. Configs are protected during deployment; editing development's copy does not update production's private config automatically.
- **No saved stream URL / unsupported stream URL:** `/stream` is saved per machine. Set it on production to the actual current broadcast video URL, not a channel `/@handle/live` page or a different ended video.
- **Zero saved messages:** collection has not succeeded. Resolve its configuration/API/video error before investigating Discord delivery or pitch clustering.
- **Saved messages with pending Discord deliveries:** the Google read worked. Check the enabled bot, destination ID, and **Manage Webhooks** permission, or supply `ChatDiscordWebhookUrl` for that channel.
- **Delivered messages but no pitches:** check `EnableChatPitches`, the generator target and prompt files, and the cluster-review status/cadence.
- **Invalid settings plus “API key missing” on an older build:** a rejected setting previously replaced the active settings with empty defaults, making the key indicator misleading. Current builds preserve credential-presence diagnostics and name the invalid field without showing its value. `ChatClusterIdleSeconds: 30` is now valid; older builds require at least 60. On an older build, use 60 and restart if `/refresh` fails.
- **Refresh reports a handler failure:** current builds continue through other handlers, contexts and machine-wide collectors, then report the failing config/handler and exception type. Logs include its stack trace without raw exception messages that might contain credentials. The failing handler still needs investigation; a partial refresh does not claim every setting applied successfully.

Google errors with codes such as `API_KEY_SERVICE_BLOCKED`, `API_KEY_HTTP_REFERRER_BLOCKED`, or `API_KEY_IP_ADDRESS_BLOCKED` now include a specific action hint. `videoNotFound` distinguishes a missing/inaccessible video from a valid video with no active chat. An HTTP error from a non-JSON gateway response retains its status without displaying its body.

Failure diagnostics and retry delays survive a restart. After correcting a failure, the admin `/refresh` command retries that failed read immediately rather than waiting out its previous backoff. Healthy reads retain YouTube's polling interval. Never share the actual API key for diagnosis; the status and a config block with key/token values replaced by `REDACTED` are sufficient for the next investigation step.

## Storage and recovery

Files are under `Application.persistentDataPath/youtube-chat`:

- `messages/<hash>.json`: video/chat/message identity, viewer name/channel ID, original text/time, reception time, retry state, and confirmed Discord receipt.
- `cursor.json`: active video/chat ID, continuation token, and next scheduled read.

Messages are written atomically before the continuation token advances. Redelivered pages and normal restarts are deduplicated by video/message ID. Discord delivery is an independent durable outbox: failures retain the message and retry with bounded backoff, including after a restart. Success is recorded only after Discord returns a message ID.

Webhook execution uses `wait=true`, and successful message IDs are saved before the outbox considers a message delivered. Ordinary restarts do not repost confirmed deliveries. Discord's webhook API does not provide the bot-message nonce guarantee: a crash or connection loss after acceptance but before receiving/saving the receipt can still cause a duplicate on retry. Delivery is not claimed to be exactly-once.

Back up this directory. Corrupt archives stop intake rather than forgetting delivery history. Correct the saved files or permissions, then restart HBOx. Viewer messages remain archived until an operator removes them; no automatic retention policy is configured.

## Cadence, quota, and limitations

The collector uses `liveChatMessages.list` at a minimum interval of **60 seconds**, or a longer interval requested by YouTube. Configuration allows 60–3600 seconds. At 60 seconds, reads use about **7,200 quota units per uninterrupted day**, plus video lookups and other project usage. Google's currently documented default shared allocation is 10,000 units/day; each chat list call costs five units. A 120-second interval uses roughly half as many read units. Monitor the project's actual quota.

Quota failures pause reads for an hour; key/permission failures back off for fifteen minutes. Neither blocks delivery of saved messages. Ended broadcasts or videos without an active chat are checked again after five minutes. If the broadcast changes, update `/stream`.

Initial collection returns recent available history, not an unrestricted archive of previous days. Long outages or busy chats can leave gaps the API cannot recover. Invalid continuation tokens are reset without discarding saved messages. The current implementation suits the present low-volume stream; high-volume real-time chat would benefit from streaming intake.

## Verification

Run `./Tests/YouTube/Run.ps1`. It tests production storage, URL parsing, continuation commits, deduplication, restarts, receipts/retries, server wait intervals, quota errors, stream changes, config reload, and HTTP parsing with mocked network boundaries. It never calls Google or posts to Discord.

The same runner also tests conversation grouping, singleton requests, quiet/window/count/size boundaries, cross-broadcast isolation, admission/lookback, persistent membership, cancellation, retry state and cadence. `./Tests/WebSources/Run.ps1` tests the actual shared pitch/evaluator/store pipeline, including YouTube provenance, rejection deduplication, publication retries, and vote-gated episode queueing.

Relay tests are in `Tests/Discord/DiscordTests.csproj`; its executable accepts `--youtube-only` for webhook creation/reuse, explicit webhook destinations, viewer names/avatars, plain text, mention/embed suppression, display limits, cancellation, missing receipts, and the unchanged pitch bridge against mocked Discord REST.

Optional browser checks: install Playwright with `npm install --prefix Temp/BeatTests playwright`, then run `node Tests/YouTube/InboxBrowserTests.cjs`. This checks the real dashboard with fixture responses, including status, pending/delivered rows, Unicode, escaped viewer text, and desktop/mobile rendering.

References: [Google authentication and project setup](https://developers.google.com/youtube/data/guides/authentication), [chat polling](https://developers.google.com/youtube/data/reference/rest/v3/liveChatMessages/list), [quota costs](https://developers.google.com/youtube/data/determine_quota_cost), [Discord webhook execution](https://docs.discord.com/developers/resources/webhook#execute-webhook).

### Refresh lifecycle regression check

Configuration subscriptions belong to their Unity components. Destroyed targets and explicitly owned closures are removed before reload, Discord components unregister on teardown, and Discord configuration binds to the owning parent show rather than whichever show happens to be active. This prevents refresh from invoking coroutine APIs on destroyed objects (the native Unity `obj` null-argument path). Other valid subscribers still receive configuration.

The native regression can be run with the pinned Unity editor using `-batchmode -nographics -projectPath <checkout> -executeMethod RefreshLifecycleChecks.Run -logFile <log-path>`. It creates temporary configuration with no credentials or network transports, destroys Discord subscribers, and verifies reload and parent-scene registration. Standalone refresh regression checks are also in `Tests/Discord/RuntimeCommandTests.cs`.
