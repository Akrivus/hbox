// Optional browser smoke test. npm install --prefix Temp/BeatTests playwright
// Uses fixture API responses; archive persistence and production routes are covered by the C# harness.
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { chromium } = require('../../Temp/BeatTests/node_modules/playwright');

(async () => {
    const dataRoot = path.resolve('Temp/BeatsTests/data');
    const root = fs.readdirSync(dataRoot).map(name => path.join(dataRoot, name))
        .filter(dir => fs.existsSync(path.join(dir, 'fixture.json')))
        .sort((a,b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs)[0];
    const raw = JSON.parse(fs.readFileSync(path.join(root, 'fixture.json')));
    const episode = { channelKey: 'polbots', slug: 'fixture', title: raw.Title,
        lines: raw.Nodes.filter(node => node.Actor).map((node, i) => ({ number: i+1, nodeIndex: i, speaker: node.Actor,
            text: node.Line || '*sighs* Привет 🌍 — café', sentiment: node.Reactions?.find(r => r.Actor === node.Actor)?.Sentiment || 'Neutral' })) };
    const beats = [];
    let failAvatars = false;
    const server = http.createServer(async (req, res) => {
        try {
            const url = new URL(req.url, 'http://localhost');
            if (url.pathname === '/beats' || url.pathname === '/beats.js') {
                res.setHeader('Content-Type', url.pathname.endsWith('.js') ? 'application/javascript' : 'text/html');
                return res.end(fs.readFileSync(path.resolve('Assets/StreamingAssets', url.pathname.endsWith('.js') ? 'beats.js' : 'beats.html')));
            }
            if (url.pathname === '/api/beats/avatar') {
                if (failAvatars) { res.statusCode = 404; return res.end(); }
                const upstream = await fetch(`https://raw.githubusercontent.com/Akrivus/hbox-vault/refs/heads/main/WWW/polbots/${encodeURIComponent(url.searchParams.get('speaker'))}/${encodeURIComponent(url.searchParams.get('sentiment'))}.png`);
                res.statusCode = upstream.status; res.setHeader('Content-Type', 'image/png');
                return res.end(Buffer.from(await upstream.arrayBuffer()));
            }
            res.setHeader('Content-Type', 'application/json');
            if (url.pathname === '/api/beats/episodes') return res.end(JSON.stringify([{ channelKey: 'polbots', slug: 'fixture', title: episode.title }]));
            if (url.pathname === '/api/beats/transcript') return res.end(JSON.stringify(episode));
            if (url.pathname === '/api/beats' && req.method === 'GET') return res.end(JSON.stringify(beats));
            if (url.pathname === '/api/beats' && req.method === 'POST') {
                let body = ''; for await (const chunk of req) body += chunk;
                const request = JSON.parse(body);
                const source = request.sourceBeatId ? beats.find(beat => beat.id === request.sourceBeatId).lines : episode.lines;
                const choices = new Map(request.selections.map(line => [line.number, line.text]));
                const beat = { ...request, id: String(beats.length + 1).padStart(32, '0'), episodeTitle: episode.title, episodeSlug: episode.slug,
                    lines: source.filter(line => choices.has(line.number)).map(line => ({ ...line, originalText: line.originalText ?? line.text, text: choices.get(line.number) })) };
                beats.unshift(beat); return res.end(JSON.stringify(beat));
            }
            res.statusCode = 404; res.end('{}');
        } catch (error) { res.statusCode = 500; res.end(JSON.stringify({ message: error.message })); }
    });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    const base = `http://127.0.0.1:${server.address().port}`;
    const executablePath = process.env.BEAT_BROWSER || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
    let browser;
    try {
        browser = await chromium.launch({ executablePath, headless: true });
        const context = await browser.newContext({ acceptDownloads: true });
        const page = await context.newPage();
        const errors = []; page.on('pageerror', error => errors.push(error.message));
        await page.goto(base + '/beats?channelKey=polbots&slug=fixture');
        await page.locator('.line').first().waitFor();
        assert.equal(await page.locator('.line').count(), 8);
        assert.equal(await page.locator('.line.selected').count(), 0);
        assert.equal(await page.locator('#save').isDisabled(), true);
        await page.locator('#select-all').click();
        await page.locator('.line[data-number="3"] input').uncheck();
        await page.locator('.line[data-number="8"] input').uncheck();
        const editedLine = page.locator('.line[data-number="4"] textarea');
        await editedLine.fill('A draft edit.');
        await page.locator('.line[data-number="4"] button').click();
        assert.equal(await editedLine.inputValue(), 'I did no such thing. I may have improved it.');
        await editedLine.fill('I may have improved it. Just a little.');
        await page.locator('#title').fill('Folder trouble • test');
        await page.waitForFunction(() => document.getElementById('details').textContent.startsWith('6 messages'));
        await page.locator('#save').click();
        await page.waitForFunction(() => !document.getElementById('export').disabled);
        assert.deepEqual(beats[0].lines.map(line => line.number), [1, 2, 4, 5, 6, 7]);
        assert.equal(beats[0].lines.find(line => line.number === 4).text, 'I may have improved it. Just a little.');
        assert.equal(beats[0].title, 'Folder trouble • test');
        const downloadEvent = page.waitForEvent('download'); await page.locator('#export').click();
        const download = await downloadEvent;
        const output = path.resolve('Temp/BeatsTests/beat-preview.png'); await download.saveAs(output);
        const png = fs.readFileSync(output);
        assert.equal(png.readUInt32BE(16), 960); assert.ok(png.readUInt32BE(20) > 500);
        await page.screenshot({ path: 'Temp/BeatsTests/studio-desktop.png', fullPage: true });
        await page.reload();
        await page.locator('.saved-row').first().click();
        await page.waitForFunction(() => !document.getElementById('export').disabled);
        assert.equal(await editedLine.inputValue(), 'I may have improved it. Just a little.');
        await page.setViewportSize({ width: 390, height: 844 });
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
        await page.screenshot({ path: 'Temp/BeatsTests/studio-mobile.png', fullPage: true });
        await page.locator('#clear-selection').click();
        assert.equal(await page.locator('#save').isDisabled(), true);
        assert.equal(await page.locator('#export').isDisabled(), true);
        await page.locator('.line[data-number="4"] input').check();
        await editedLine.fill('A second edit.');
        await page.locator('#save').click();
        await page.waitForFunction(() => !document.getElementById('export').disabled);
        assert.equal(beats.length, 2);
        assert.equal(beats[0].sourceBeatId, beats[1].id);
        assert.equal(beats[0].lines.length, 1);
        assert.equal(beats[0].lines[0].text, 'A second edit.');
        assert.equal(beats[1].lines.find(line => line.number === 4).text, 'I may have improved it. Just a little.');
        await editedLine.fill('   ');
        assert.equal(await page.locator('#save').isDisabled(), true);
        assert.deepEqual(errors, []);
        await context.close();
        failAvatars = true;
        const broken = await browser.newPage();
        await broken.goto(base + '/beats?channelKey=polbots&slug=fixture');
        await broken.locator('#select-all').click();
        await broken.waitForFunction(() => document.getElementById('empty').textContent.includes('unavailable'));
        assert.equal(await broken.locator('#export').isDisabled(), true);
        assert.equal(await broken.locator('#save').isDisabled(), false);
        console.log('PASS: individual selection, middle-line omission, edits and reset, PNG export, reopen and save copy, empty-text validation, mobile layout, and missing avatars.');
        console.log('Preview: ' + output);
    } finally { if (browser) await browser.close(); server.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
