# Manual beat exporter

Open **Beat studio** in the operator control panel, or **Create beat** on a replay card. The page is `/beats` on the same HBOx server. Restart Editor play mode or deploy a new player build to load the new routes and StreamingAssets.

1. Search for a saved episode by title, channel, or episode ID and select it.
2. Check the individual dialogue lines to include. Leave any unwanted middle lines unchecked. **Select all** and **Clear selection** help with larger selections.
3. Edit the text directly for this beat. **Reset original text** restores a line's original episode dialogue. Edits to unchecked lines remain in the editor but are omitted from the image.
4. Optionally name the beat, then select **Save beat**.
5. Check the preview and select **Download PNG**. The browser chooses the download location.

The page lists all episodes in loaded channels' configured replay folders, including episodes outside playback's age window. Only checked lines are exported, in original episode order. Non-dialogue nodes without a speaker are excluded. Text changes apply only to the saved beat; the original episode is never modified. Character names, avatars, and source attribution stay attached to their original lines. Stage directions marked with asterisks are italicized; bold text is supported. The image uses a 960-pixel canvas with large text, circular character avatars, names, and a small channel label. The preview and PNG use the same renderer.

Saved beats are JSON snapshots in `Application.persistentDataPath/beats/<id>.json`. They retain channel, episode ID/title, original line numbers and node indices, included dialogue, edited and original text, expressions, and save time. They exclude generated thoughts and audio. Reopen a beat from **Saved beats** to export it again or edit/deselect its messages and **Save as new beat**, even if the original episode file has moved. Saving a new copy preserves the older version. Older range-based saved beats also remain readable and editable. Reopened beats contain their saved messages; choose the original episode if you want to bring back other omitted lines. Back up the `beats` directory with the runtime data. PNG files are downloaded to the operator's browser machine; they are not automatically written beside the server's JSON files.

Avatars use the channel's existing Discord `AvatarURL` layout: `<base>/<character>/<sentiment>.png`, using the speaking character's reaction for each line and `Neutral` when none is recorded. The server fetches and caches PNGs, so browser CORS support on the image host is unnecessary. The configured base must use HTTPS. Internet access to the avatar host is needed after server restart; image bytes are not embedded in saved beats. An unavailable avatar produces a visible error and prevents image export; saving the selected dialogue remains available. Correct the avatar config/files and reopen the saved beat to retry.

Selections must contain 1–100 dialogue lines, each with nonempty text of at most 4,000 characters, and at most 100,000 characters total. Previews exceeding 16,000 pixels in height request fewer selected messages. These are bounds on image generation, not a target publishing length. Short, self-contained exchanges will generally be more readable on phones.

## Verification

Run `./Tests/Beats/Run.ps1` for archive, validation, expression mapping, source-move persistence, Unicode, and image layout tests. The production HTTP adapter is compiled against boundary stubs. Add `--http` to exercise its endpoints on `http://localhost:18789/`; Windows must allow that listener prefix. The optional `--serve` flag leaves a fixture server running for inspection.

For browser checks, install Playwright locally with `npm install --prefix Temp/BeatTests playwright`, then run `node Tests/Beats/BrowserTests.cjs`. The test uses installed Edge by default (`BEAT_BROWSER` can select another Chromium executable), mock API responses, and actual hosted Polbots avatars. It verifies individual selection, skipping a middle line, editing and reset, saving/reopening new copies, PNG download, mobile layout, empty-selection/text validation, and avatar failures. Screenshots and the exported example are written under `Temp/BeatsTests`.

## API

- `GET /api/beats/episodes`: all archived episode metadata for loaded channels; optional `channelKey`.
- `GET /api/beats/transcript?channelKey=polbots&slug=<episode>`: public dialogue and per-line expressions, without deserializing Unity actors or voice audio.
- `POST /api/beats`: `{ "channelKey": "polbots", "slug": "<episode>", "title": "Optional title", "selections": [{ "number": 1 }, { "number": 4, "text": "Edited dialogue" }] }`. Each number refers to the original transcript line; omit `text` to retain its current source text. The server validates line identities and restores episode order. It copies names, expressions, original text, and node references from the source. Empty or duplicate selections are rejected. Legacy `firstLine`/`lastLine` requests remain supported when `selections` is omitted.
- Add `"sourceBeatId": "<saved beat ID>"` to save an edited copy from a stored beat snapshot. The source episode file is not needed, and the parent beat is not overwritten.
- `GET /api/beats`: saved snapshots, newest first.
- `GET /api/beats/avatar?channelKey=polbots&speaker=Britain&sentiment=Smug`: a PNG from the configured avatar directory, with bounded fetch time and size.
