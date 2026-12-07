// Optional: npm install --prefix Temp/BeatTests playwright
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { chromium } = require('../../Temp/BeatTests/node_modules/playwright');
(async () => {
    const sample = { enabled: true, collectionStatus: 'Collecting YouTube chat', deliveryStatus: 'Waiting to retry Discord delivery', pendingCount: 1, savedCount: 2,
        pitchStatus: 'Waiting for the next pitch review slot', pendingClusters: 2,
        messages: [ { authorName: 'A viewer', text: 'Can Honduras join? <img src=x onerror=alert(1)>', publishedAt: '2026-12-06T12:00:00Z', deliveryError: 'Discord delivery failed; check bot permissions and connection' },
            { authorName: 'Another viewer', text: 'Привет 🌍', publishedAt: '2026-12-06T11:59:00Z', discordMessageId: 'receipt' } ] };
    const server = http.createServer((req, res) => {
        if (req.url === '/') { res.setHeader('Content-Type', 'text/html'); return res.end(fs.readFileSync('Assets/StreamingAssets/index.html')); }
        res.setHeader('Content-Type', 'application/json');
        res.end(JSON.stringify(req.url.startsWith('/api/youtube/chat') ? sample
            : req.url.startsWith('/api/replays?') ? [{ channelKey: 'polbots', slug: 'fixture', title: 'An archived episode' }] : []));
    });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    let browser;
    try {
        browser = await chromium.launch({ executablePath: process.env.BEAT_BROWSER || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true });
        const page = await browser.newPage(); const errors = []; page.on('pageerror', error => errors.push(error.message));
        await page.goto(`http://127.0.0.1:${server.address().port}/`);
        await page.waitForFunction(() => document.getElementById('youtube-chat-status').textContent.includes('1 pending'));
        assert.match(await page.locator('#youtube-chat-status').textContent(), /2 clusters awaiting review/);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Can Honduras join/);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Привет/);
        assert.equal(await page.locator('#youtube-chat-feed img').count(), 0);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Sent to Discord/);
        assert.equal(await page.locator('#replay-feed a[href="/beats?channelKey=polbots&slug=fixture"]').count(), 1);
        assert.equal(await page.locator('#pitch-feed a[href^="/beats"]').count(), 0);
        const card = page.locator('#youtube-chat-status').locator('..');
        fs.mkdirSync('Temp/YouTubeTests', { recursive: true });
        await card.screenshot({ path: 'Temp/YouTubeTests/inbox-desktop.png' });
        await page.setViewportSize({ width: 390, height: 844 });
        await card.screenshot({ path: 'Temp/YouTubeTests/inbox-mobile.png' });
        assert.deepEqual(errors, []);
        console.log('PASS: YouTube inbox status, pending/delivered rows, Unicode, escaped viewer text, and desktop/mobile rendering.');
    } finally { if (browser) await browser.close(); server.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
