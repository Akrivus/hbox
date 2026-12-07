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

For `ChatDiscordChannelId`, enable Discord **User Settings → Advanced → Developer Mode**, then right-click the destination text channel and choose **Copy Channel ID**. Use its numeric ID, not a `#channel-name` or webhook URL. A separate `#youtube-requests` channel is useful, but any chosen text channel works. The existing HBOx bot must be enabled, have its token configured, and have **View Channel**, **Send Messages**, and **Embed Links** permissions there. No additional bot or webhook is required.

Confirm `/stream` returns the current **broadcast video** URL. Supported forms include `youtube.com/watch?v=<video-id>`, `youtu.be/<video-id>`, and `youtube.com/live/<video-id>`. A channel's `youtube.com/@handle/live` link is not a video identifier; use `/stream set:<actual broadcast URL>` instead. Update `/stream` when creating a different broadcast. URL changes are detected automatically and rebind collection immediately.

Deploy/rebuild the updated player, or restart Editor play mode, to load the feature. Apply later configuration changes with the existing admin `/refresh` command. Setting `EnableChatIntake: false` or removing the shared block and refreshing stops collection and relay; saved messages remain on disk.

## Check that it works

1. Open **Activity → YouTube Chat Inbox** in the control panel. It shows collection/delivery status, pending count, saved count, and recent messages. The API key is never returned to the browser.
2. Look for **Collecting YouTube chat**. Resolve any missing configuration, unsupported-link, or API error status first.
3. Post a short request in the public live chat. Within roughly one polling interval it should appear in the inbox and chosen Discord channel, with the viewer name, original text, broadcast link, and send time.
4. Close the YouTube page. Collection continues while HBOx runs. Verify another message arrives without keeping the chat open.

Raw intake forwards **all viewer-authored text**, including Super Chat comments, for manual review. It does not rely on English request keywords, so casual requests and other languages remain visible. System membership events and empty messages are excluded. Forwarded text cannot ping Discord members. Automatic pitch review is a separate optional step described below; intake does not reply on YouTube or DM viewers.

## Automatic pitches from conversation clusters

Set these fields in the existing shared `youtube` block, then use `/refresh` after deploying the updated code:

```json
"EnableChatPitches": true,
"ChatPitchGeneratorSlug": "default"
```

These are fields inside the existing JSON object, not a separate object. `EnableChatIntake` must also be true. `default` resolves to the active scene/context's `default` ChatGenerator when a cluster is submitted. It is also the default when this field is omitted. A full slug such as `polbots-default` or `pbnn-default` pins submissions to that specific loaded generator, independently of the active scene. Already queued work retains its concrete generator through review and voting even if the scene changes. If the requested generator is unavailable, the cluster stays pending for retry; it never falls back to a different show. An unsubmitted retry of `default` resolves using the scene active at that later attempt.

Pitch cards default to `ChatDiscordChannelId`. Set optional `ChatPitchDiscordChannelId` to another numeric channel ID if raw messages and voting cards should go to separate channels. The same bot needs voting/pinning permissions there as for normal pitch cards.

The pipeline is **archived messages → conversation cluster → shared pitch generator → normal evaluator → Discord voting → normal approved-idea queue**. It never treats chat participation as approval votes or queues an episode before the configured voting threshold is met. Both accepted and evaluator-rejected clusters are remembered, preventing repeated regeneration of the same conversation. Failed interpretation/publication stays pending and retries.

Default clustering and review settings:

| Field | Default | Meaning |
| --- | --- | --- |
| `ChatClusterIdleSeconds` | 120 | Close a conversation after two quiet minutes. A single useful request can form a cluster. |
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

## Storage and recovery

Files are under `Application.persistentDataPath/youtube-chat`:

- `messages/<hash>.json`: video/chat/message identity, viewer name/channel ID, original text/time, reception time, retry state, and confirmed Discord receipt.
- `cursor.json`: active video/chat ID, continuation token, and next scheduled read.

Messages are written atomically before the continuation token advances. Redelivered pages and normal restarts are deduplicated by video/message ID. Discord delivery is an independent durable outbox: failures retain the message and retry with bounded backoff, including after a restart. Success is recorded only after Discord returns a message ID.

A stable nonce reduces duplicate posts after ambiguous short outages. Discord's nonce deduplication lasts only a few minutes, so a crash after acceptance but before saving the receipt can still produce a duplicate after a long interruption. Delivery is not claimed to be exactly-once.

Back up this directory. Corrupt archives stop intake rather than forgetting delivery history. Correct the saved files or permissions, then restart HBOx. Viewer messages remain archived until an operator removes them; no automatic retention policy is configured.

## Cadence, quota, and limitations

The collector uses `liveChatMessages.list` at a minimum interval of **60 seconds**, or a longer interval requested by YouTube. Configuration allows 60–3600 seconds. At 60 seconds, reads use about **7,200 quota units per uninterrupted day**, plus video lookups and other project usage. Google's currently documented default shared allocation is 10,000 units/day; each chat list call costs five units. A 120-second interval uses roughly half as many read units. Monitor the project's actual quota.

Quota failures pause reads for an hour; key/permission failures back off for fifteen minutes. Neither blocks delivery of saved messages. Ended broadcasts or videos without an active chat are checked again after five minutes. If the broadcast changes, update `/stream`.

Initial collection returns recent available history, not an unrestricted archive of previous days. Long outages or busy chats can leave gaps the API cannot recover. Invalid continuation tokens are reset without discarding saved messages. The current implementation suits the present low-volume stream; high-volume real-time chat would benefit from streaming intake.

## Verification

Run `./Tests/YouTube/Run.ps1`. It tests production storage, URL parsing, continuation commits, deduplication, restarts, receipts/retries, server wait intervals, quota errors, stream changes, config reload, and HTTP parsing with mocked network boundaries. It never calls Google or posts to Discord.

The same runner also tests conversation grouping, singleton requests, quiet/window/count/size boundaries, cross-broadcast isolation, admission/lookback, persistent membership, cancellation, retry state and cadence. `./Tests/WebSources/Run.ps1` tests the actual shared pitch/evaluator/store pipeline, including YouTube provenance, rejection deduplication, publication retries, and vote-gated episode queueing.

Relay tests are in `Tests/Discord/DiscordTests.csproj`; its executable accepts `--youtube-only` for destination, original text/link, mention suppression, stable nonce, cancellation, and missing-receipt checks against mocked Discord REST.

Optional browser checks: install Playwright with `npm install --prefix Temp/BeatTests playwright`, then run `node Tests/YouTube/InboxBrowserTests.cjs`. This checks the real dashboard with fixture responses, including status, pending/delivered rows, Unicode, escaped viewer text, and desktop/mobile rendering.

References: [Google authentication and project setup](https://developers.google.com/youtube/data/guides/authentication), [chat polling](https://developers.google.com/youtube/data/reference/rest/v3/liveChatMessages/list), [quota costs](https://developers.google.com/youtube/data/determine_quota_cost), [Discord message creation and nonce behavior](https://docs.discord.com/developers/resources/message#create-message).
