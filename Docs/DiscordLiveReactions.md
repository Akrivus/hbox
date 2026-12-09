# Discord mentions as on-air reactions

Deploy a build containing Discord live reactions. In the existing `Type: "discord"` object in **hbox.json**, add:

```json
"LiveReactions": {
  "Enabled": true,
  "ChannelIds": ["YOUR_DISCORD_CHANNEL_ID"]
}
```

Use actual numeric channel IDs. Keep your existing `EnableBot`, bot token and other settings. Run `/refresh` after changing configuration. Shared Discord settings are inherited by show configurations; an existing show-specific `LiveReactions` object can override the shared values. Do not add these settings to the YouTube block. YouTube intake and chat reactions can be disabled independently; Discord mentions still work.

The bot must be connected and able to view the selected server channels. Mention its actual Discord user with accompanying text, for example `@Polbots France is getting cooked today`. Typing its plain name without selecting a Discord mention does not count. The target is the show active when the main-thread intake admits the message, using that show's Default generator, current cast, recently completed spoken lines, previous performed audience exchanges and any current match state.

Only new human-authored messages with an explicit `<@bot-id>` or `<@!bot-id>` token and matching Discord mention metadata qualify. Both ordinary messages and replies with an explicit mention work. Editing an existing message to add a mention does not trigger a reaction. An automatic reply ping, a bare mention without accompanying text, DMs, system events, webhook messages, bot messages, self messages and mentions outside the channel allowlist are ignored. Thread IDs must be explicitly allowlisted; a parent-channel entry does not implicitly enable all its threads. Attachments and referenced-message bodies are not fetched by this trigger.

Mention-only intake enables the `GUILD_MESSAGES` gateway intent. It does **not** add the privileged `MESSAGE_CONTENT` intent: Discord makes content available for messages mentioning the app. Existing submission-channel intake can still require that broader intent independently. No new API key, webhook, slash command, or outgoing Discord reply is needed. See [Discord's Message Content intent documentation](https://docs.discord.com/developers/events/gateway#message-content-intent).

## Timing and playback

Optional settings inside `LiveReactions`:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | false | Opt in to bot mention reactions. |
| `ChannelIds` | [] | Required numeric channel allowlist when enabled. |
| `IdleSeconds` | 15 | Quiet time closing a small mention conversation. |
| `WindowSeconds` | 60 | Maximum conversation span before reacting. |
| `MinimumIntervalSeconds` | 60 | Reserve the next shared audience attempt at least this long after an attempt. |
| `MaxAgeSeconds` | 600 | Expire stale messages and unplayed responses. |
| `MaxMessages` | 10 | Maximum mention messages in an exchange. |
| `MaxLines` | 4 | Maximum dialogue lines, bounded to 240 characters each. |
| `EnableScenePitches` | true | Route explicit scene requests to normal pitch review when live mentions are enabled. |
| `ScenePitchMinimumIntervalSeconds` | 180 | Minimum interval between Discord scene review attempts, including retries. |

Only qualifying mentions enter the conversation; ordinary nearby Discord messages do not get ingested implicitly. One mention is sufficient. Speech and model latency, existing audience cooldowns, current playback and soccer priority add to the quiet window. The service can deliberately return no response for unsuitable input. Quick chatter inserts voiced dialogue between lines without a pitch or vote. Explicit scene requests are excluded from interrupts and enter normal pitch/evaluation/voting for the active generator, using its usual webhook publisher unless its submission policy overrides the channel. A qualifying live mention bypasses generic channel submission intake so it cannot produce both an interrupt and a scene pitch.

YouTube and Discord now share a single durable reaction ledger, cooldown and performed history. Source identity is preserved in prompts and receipts; YouTube receipt identities from the earlier build remain compatible. A shared generation gate prevents overlapping audience generations, even when multiple bot sessions are loaded. Soccer reactions retain priority. Score, phase, episode, show, or source-configuration changes suppress stale generated or queued dialogue. In-flight model/speech calls may finish, but invalidated results cannot enter playback.

Discord mention messages are saved on the main thread under `discord-live-reactions/<bot-user-id>/messages.json`. Up to 500 recent messages are retained, with older-than-one-hour messages pruned when new messages arrive. Bot sessions with the same Discord user share that archive; repeated gateway dispatches are deduplicated. On-air receipts are still under `youtube-chat/live-reactions.json` for backward compatibility, even on servers using only Discord reactions. Discord message IDs deduplicate globally across bot sessions; YouTube messages keep their existing stream-scoped identity.

Reservations are saved before insertion. A restart or interrupted exchange may lose an acknowledgment, but never automatically replays a reserved message. Only exchanges whose entire dialogue completed enter performed history. Disabling/reloading the configuration cancels generation and removes remaining queued lines at the next dialogue boundary. A storage failure stops mention intake until restart; other Discord features continue. Mentions are admitted for the current show and cannot play on another show.

## Checking activity

The control panel includes **Discord Mention Activity** with recent capture count, current runtime status and last outcome. `/api/discord/reactions` exposes the same snapshot. It reports runtimes opened in this process; it is not a Discord viewer-presence list. The shared performed count in the API includes both YouTube and Discord exchanges.

If no mention is captured, check the connected bot identity, `LiveReactions.Enabled`, the exact channel/thread ID, the bot's View Channel permission, and that the message contains an explicit mention plus text. If captured but not performed, check the quiet window/cooldown, active show and Default generator, speech availability and soccer activity. Inspect the saved ledger for scheduled, played, skipped or interrupted receipts.

Validation: `./Tests/Discord/Run.ps1` covers mention parsing, bot/webhook/self filtering, allowlists, gateway subscription and main-thread handoff. `./Tests/LiveReactions/Run.ps1` covers the actual shared generation/playback orchestration with mocked model/speech transports, durable archives, duplicate events, show isolation, shared cooldown/history, source invalidation and overlapping generation. No live messages or paid model calls are made by those tests.

Mention the bot with `!react <message>` for an explicit quick reaction, or `!topic <premise>` for a full-scene request (`!scene` remains an alias). Common English scene-writing requests are also recognized; ambiguous chatter stays on the quick path. Natural-language routing is conservative; prefixes work regardless of the premise language. The shared prompt requires a safe author shoutout, and the runtime adds that attribution to the first spoken line. A model `NONE` result is retried once before a message is marked skipped. Scene review status is shown separately under Discord Mention Activity. Non-mention messages in configured submission channels retain their existing submission behavior.

New eligible bot mentions receive an **👀 reaction on the original message after it is saved**. This acknowledges receipt for both quick reactions and topic requests; it does not mean approval, queued playback or a completed on-air response. Duplicate gateway events do not add another acknowledgment. The bot needs **View Channel**, **Read Message History** and **Add Reactions** in the allowlisted channel. A reaction failure is logged without losing the saved request or stopping intake; failed acknowledgments are not automatically replayed. Text receipt replies remain YouTube-only.
