'use strict';

// The same canvas is previewed and downloaded, avoiding differences between DOM and image layout.
const BeatImage = (() => {
    const width = 960, left = 128, right = 40, bodySize = 32, leading = 44;
    const font = '"Segoe UI", Arial, sans-serif';
    const graphemes = text => typeof Intl.Segmenter === 'function'
        ? Array.from(new Intl.Segmenter(undefined, { granularity: 'grapheme' }).segment(text), s => s.segment)
        : Array.from(text);

    function runs(text) {
        return String(text).split(/(\*\*[^*]+\*\*|\*[^*]+\*)/g).filter(Boolean).map(part => ({
            text: part.startsWith('**') && part.endsWith('**') ? part.slice(2, -2)
                : part.startsWith('*') && part.endsWith('*') ? part.slice(1, -1) : part,
            bold: part.startsWith('**'), italic: part.startsWith('*') && !part.startsWith('**')
        }));
    }
    function setFont(ctx, run) {
        ctx.font = `${run.italic ? 'italic ' : ''}${run.bold ? '600 ' : ''}${bodySize}px ${font}`;
    }
    function wrap(ctx, text) {
        const rows = [[]]; let x = 0;
        for (const run of runs(text)) {
            setFont(ctx, run);
            for (const token of run.text.split(/(\n|[^\S\n]+|[^\s]+)/u).filter(Boolean)) {
                if (token === '\n') { rows.push([]); x = 0; continue; }
                const w = ctx.measureText(token).width;
                if (x + w > width - left - right && x > 0) { rows.push([]); x = 0; }
                if (x === 0 && /^\s+$/.test(token)) continue;
                if (w <= width - left - right) {
                    rows[rows.length - 1].push({ ...run, text: token, x }); x += w;
                } else {
                    for (const character of graphemes(token)) {
                        const cw = ctx.measureText(character).width;
                        if (x + cw > width - left - right && x > 0) { rows.push([]); x = 0; }
                        rows[rows.length - 1].push({ ...run, text: character, x }); x += cw;
                    }
                }
            }
        }
        return rows;
    }
    function render(canvas, beat, images) {
        const ctx = canvas.getContext('2d');
        const layouts = beat.lines.map(line => ({ line, rows: wrap(ctx, line.text) }));
        const height = 40 + layouts.reduce((sum, row) => sum + 36 + row.rows.length * leading + 30, 0) + 54;
        if (height > 16000) throw new Error('This image is too tall. Select fewer lines for a readable beat.');
        canvas.width = width; canvas.height = height;
        ctx.fillStyle = '#1d1e24'; ctx.fillRect(0, 0, width, height); ctx.textBaseline = 'top';
        let y = 40;
        for (const { line, rows } of layouts) {
            const avatar = images.get(line.speaker + '\n' + line.sentiment);
            ctx.save(); ctx.beginPath(); ctx.arc(70, y + 32, 32, 0, Math.PI * 2); ctx.clip();
            ctx.drawImage(avatar, 38, y, 64, 64); ctx.restore();
            ctx.fillStyle = '#f4f5f9'; ctx.font = `600 30px ${font}`;
            ctx.fillText(line.speaker, left, y, width - left - right);
            y += 36;
            for (const row of rows) {
                for (const run of row) {
                    setFont(ctx, run); ctx.fillStyle = run.italic ? '#b9becb' : '#e0e2e9';
                    ctx.fillText(run.text, left + run.x, y);
                }
                y += leading;
            }
            y += 30;
        }
        ctx.fillStyle = '#9299ab'; ctx.font = `22px ${font}`;
        ctx.fillText(beat.channelKey === 'polbots' ? 'polbots' : beat.channelKey, 38, height - 42);
        return canvas;
    }
    return { render, wrap };
})();

if (typeof module !== 'undefined') module.exports = BeatImage;

if (typeof document !== 'undefined') (() => {
    const $ = id => document.getElementById(id);
    let episodes = [], saved = [], episode = null, selection = null, savedBeat = null, previewVersion = 0, episodeVersion = 0;
    let sourceBeatId = null;
    const edits = new Map();
    const imageCache = new Map();
    function status(text, error = false) { $('status').textContent = text; $('status').classList.toggle('error', error); }
    async function api(url, options) {
        const response = await fetch(url, { cache: 'no-store', ...options });
        const data = await response.json();
        if (!response.ok) throw new Error(data.message || `Request failed (${response.status}).`);
        return data;
    }
    function image(url) {
        if (!imageCache.has(url)) imageCache.set(url, new Promise((resolve, reject) => {
            const img = new Image(); img.onload = () => resolve(img);
            img.onerror = () => { imageCache.delete(url); reject(new Error('Avatar could not be loaded. Check the channel’s Discord AvatarURL and image files, then try again.')); };
            img.src = url;
        }));
        return imageCache.get(url);
    }
    async function avatars(beat) {
        const images = new Map();
        await Promise.all(beat.lines.map(async line => {
            const key = line.speaker + '\n' + line.sentiment;
            const query = new URLSearchParams({ channelKey: beat.channelKey, speaker: line.speaker, sentiment: line.sentiment });
            const img = await image('/api/beats/avatar?' + query);
            images.set(key, img);
        }));
        return images;
    }
    async function preview(beat) {
        const version = ++previewVersion;
        $('export').disabled = true; $('preview').hidden = true; $('empty').hidden = false;
        $('empty').textContent = 'Loading character avatars…';
        try {
            const images = await avatars(beat);
            if (version !== previewVersion) return;
            BeatImage.render($('preview'), beat, images);
            $('preview').hidden = false; $('empty').hidden = true;
            $('export').disabled = !savedBeat;
            $('details').textContent = `${beat.lines.length} messages · ${$('preview').width} × ${$('preview').height} PNG · ${savedBeat ? 'Saved' : 'Unsaved selection'}`;
            return true;
        } catch (error) {
            if (version !== previewVersion) return;
            $('empty').textContent = 'Preview unavailable. Your dialogue selection can still be saved.';
            status(error.message, true);
            return false;
        }
    }
    function renderOptions() {
        const query = $('search').value.toLowerCase();
        const current = $('episode').value;
        $('episode').replaceChildren(new Option('Choose an episode…', ''));
        episodes.forEach((item, index) => {
            if (`${item.title} ${item.slug} ${item.channelKey}`.toLowerCase().includes(query))
                $('episode').add(new Option(`[${item.channelKey}] ${item.title || item.slug}`, String(index)));
        });
        $('episode').value = current;
    }
    function renderTranscript() {
        $('transcript').replaceChildren();
        for (const line of episode?.lines || []) {
            const row = document.createElement('div'); row.className = 'line'; row.dataset.number = line.number;
            const state = edits.get(line.number);
            const label = document.createElement('label'); label.className = 'line-heading';
            const include = document.createElement('input'); include.type = 'checkbox'; include.checked = state.included;
            include.setAttribute('aria-label', `Include line ${line.number}: ${line.speaker}`);
            const name = document.createElement('strong'); name.textContent = `${line.number}. ${line.speaker}`;
            label.append(include, name);
            const text = document.createElement('textarea'); text.value = state.text; text.maxLength = 4000;
            text.setAttribute('aria-label', `Dialogue for line ${line.number}`);
            text.rows = Math.min(6, Math.max(2, Math.ceil(state.text.length / 65)));
            const reset = document.createElement('button'); reset.type = 'button'; reset.textContent = 'Reset original text';
            const badge = document.createElement('span'); badge.className = 'edit-label'; badge.textContent = 'Edited for this beat';
            function markEdited() {
                const changed = state.text !== (line.originalText ?? line.text);
                row.classList.toggle('edited', changed); badge.hidden = !changed; reset.disabled = !changed;
            }
            include.addEventListener('change', () => { state.included = include.checked; updateSelection(); });
            text.addEventListener('input', () => { state.text = text.value; markEdited(); updateSelection(); });
            reset.addEventListener('click', () => { state.text = line.originalText ?? line.text; text.value = state.text; markEdited(); updateSelection(); });
            row.append(label, text, reset, badge); markEdited();
            $('transcript').append(row);
        }
    }
    function updateSelection() {
        savedBeat = null; selection = null; $('save').disabled = true; $('export').disabled = true;
        for (const row of $('transcript').children) {
            const state = edits.get(+row.dataset.number);
            row.classList.toggle('selected', state.included);
            row.querySelector('input').checked = state.included;
        }
        const chosen = (episode?.lines || []).filter(line => edits.get(line.number)?.included);
        const invalidText = chosen.some(line => !edits.get(line.number).text.trim() || edits.get(line.number).text.length > 4000);
        if (!chosen.length || chosen.length > 100 || invalidText || chosen.reduce((sum, line) => sum + edits.get(line.number).text.length, 0) > 100000) {
            ++previewVersion; $('preview').hidden = true; $('empty').hidden = false;
            $('empty').textContent = invalidText ? 'Give each included line some dialogue, or uncheck it to omit it.' : 'Select between 1 and 100 lines to preview your beat.';
            $('details').textContent = `${chosen.length} messages selected`; return;
        }
        const lines = chosen.map(line => ({ ...line, originalText: line.originalText ?? line.text, text: edits.get(line.number).text }));
        selection = { channelKey: episode.channelKey, episodeSlug: episode.slug, episodeTitle: episode.title,
            title: $('title').value.trim() || episode.title, sourceBeatId, lines };
        $('save').textContent = sourceBeatId ? 'Save as new beat' : 'Save beat';
        $('save').disabled = false;
        preview(selection);
    }
    async function chooseEpisode() {
        const version = ++episodeVersion; ++previewVersion;
        episode = selection = savedBeat = null; $('save').disabled = $('export').disabled = true;
        sourceBeatId = null; edits.clear(); $('save').textContent = 'Save beat';
        $('title').readOnly = false;
        $('select-all').disabled = $('clear-selection').disabled = true; $('transcript').replaceChildren();
        $('preview').hidden = true; $('empty').hidden = false; $('empty').textContent = 'Loading transcript…';
        const item = episodes[Number($('episode').value)];
        if ($('episode').value === '' || !item) { $('empty').textContent = 'Choose an episode to begin.'; return; }
        try {
            const result = await api('/api/beats/transcript?' + new URLSearchParams({ channelKey: item.channelKey, slug: item.slug }));
            if (version !== episodeVersion) return;
            episode = result; $('title').value = '';
            $('select-all').disabled = $('clear-selection').disabled = false;
            for (const line of episode.lines) edits.set(line.number, { included: false, text: line.text });
            renderTranscript(); updateSelection(); status(`${episode.title} · ${episode.lines.length} dialogue lines`);
        } catch (error) { if (version === episodeVersion) { status(error.message, true); $('empty').textContent = 'Transcript could not be loaded.'; } }
    }
    function renderSaved() {
        $('saved-list').replaceChildren();
        if (!saved.length) $('saved-list').textContent = 'No saved beats yet.';
        for (const beat of saved) {
            const button = document.createElement('button'); button.className = 'saved-row'; button.textContent = beat.title;
            const detail = document.createElement('small'); detail.textContent = `${beat.channelKey} · ${beat.episodeTitle} · ${beat.lines.length} selected messages`;
            button.append(detail); button.addEventListener('click', () => {
                ++episodeVersion; sourceBeatId = beat.id;
                episode = { channelKey: beat.channelKey, slug: beat.episodeSlug, title: beat.episodeTitle, lines: beat.lines.map(line => ({ ...line })) };
                edits.clear(); for (const line of episode.lines) edits.set(line.number, { included: true, text: line.text });
                $('select-all').disabled = $('clear-selection').disabled = false; $('title').value = beat.title;
                $('title').readOnly = false;
                renderTranscript(); updateSelection(); savedBeat = beat;
                $('save').disabled = true; $('episode').value = '';
                preview(beat); status('Opened saved beat. Edit or deselect lines, then save a new copy.');
            }); $('saved-list').append(button);
        }
    }
    $('search').addEventListener('input', renderOptions);
    $('episode').addEventListener('change', chooseEpisode);
    $('title').addEventListener('input', () => { if (episode) updateSelection(); });
    for (const [id, included] of [['select-all', true], ['clear-selection', false]]) $(id).addEventListener('click', () => {
        for (const state of edits.values()) state.included = included;
        updateSelection();
    });
    $('save').addEventListener('click', async () => {
        if (!selection || !episode) return;
        const version = previewVersion, current = selection;
        $('save').disabled = true;
        try {
            const beat = await api('/api/beats', { method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ title: current.title, channelKey: current.channelKey, slug: current.episodeSlug, sourceBeatId: current.sourceBeatId,
                    selections: current.lines.map(line => ({ number: line.number, text: line.text })) }) });
            saved.unshift(beat); renderSaved();
            if (version === previewVersion) {
                savedBeat = beat;
                const ready = await preview(beat);
                if (ready) status('Beat saved. Download the PNG when the preview is ready.');
            }
        } catch (error) { status(error.message, true); if (version === previewVersion) $('save').disabled = false; }
    });
    $('export').addEventListener('click', () => {
        if (!savedBeat || $('export').disabled) return;
        const id = savedBeat.id;
        $('preview').toBlob(blob => {
            if (!blob) { status('PNG export failed. Try a smaller dialogue range.', true); return; }
            const url = URL.createObjectURL(blob), a = document.createElement('a');
            a.href = url; a.download = `beat-${id}.png`; a.click(); setTimeout(() => URL.revokeObjectURL(url), 30000);
            status('PNG download started. Your beat remains in the saved collection.');
        }, 'image/png');
    });
    async function start() {
        const results = await Promise.allSettled([api('/api/beats/episodes'), api('/api/beats')]);
        const errors = [];
        if (results[0].status === 'fulfilled') { episodes = results[0].value; renderOptions(); }
        else errors.push('Episodes: ' + results[0].reason.message);
        if (results[1].status === 'fulfilled') { saved = results[1].value; renderSaved(); }
        else errors.push('Saved beats: ' + results[1].reason.message);
        status(errors.length ? errors.join(' ') : `${episodes.length} episodes available · ${saved.length} saved beats`, errors.length > 0);
        const query = new URLSearchParams(location.search);
        const index = episodes.findIndex(item => item.channelKey === query.get('channelKey') && item.slug === query.get('slug'));
        if (index >= 0) { $('episode').value = String(index); await chooseEpisode(); }
    }
    start();
})();
