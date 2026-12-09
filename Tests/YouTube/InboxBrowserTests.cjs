// Optional: npm install --prefix Temp/BeatTests playwright
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { chromium } = require('../../Temp/BeatTests/node_modules/playwright');
(async () => {
    const sample = { enabled: true, collectionStatus: 'Collecting YouTube chat', deliveryStatus: 'Waiting to retry Discord delivery', pendingCount: 1, savedCount: 2,
        configPath: 'C:\\HBOx\\hbox.json', configFound: true, hasApiKey: true, streamUrlConfigured: true, supportedStreamUrl: true, configuredVideoId: 'abcDEF_12-3',
        lastError: { stage: 'resolve video', httpStatus: 403, reason: 'forbidden', detailReason: 'API_KEY_SERVICE_BLOCKED', hint: 'Enable YouTube Data API v3 on the Google Cloud project.' },
        pitchStatus: 'Waiting for the next pitch review slot', pendingClusters: 2,
        reactionStatus: 'Audience reaction performed', performedReactions: 3,
        topicReplyStatus: 'YouTube topic acknowledgment sent', topicRepliesSent: 1,
        messages: [ { authorName: 'A viewer', text: 'Can Honduras join? <img src=x onerror=alert(1)>', intent: 'reaction', onAirOutcome: 'no-response', publishedAt: '2026-12-06T12:00:00Z', deliveryError: 'Discord delivery failed; check bot permissions and connection' },
            { authorName: 'Another viewer', text: '!topic Привет 🌍', topicReplyOutcome: 'sent', publishedAt: '2026-12-06T11:59:00Z', discordMessageId: 'receipt' } ] };
    const server = http.createServer((req, res) => {
        if (req.url === '/') { res.setHeader('Content-Type', 'text/html'); return res.end(fs.readFileSync('Assets/StreamingAssets/index.html')); }
        res.setHeader('Content-Type', 'application/json');
        res.end(JSON.stringify(req.url.startsWith('/api/youtube/chat') ? sample
            : req.url.startsWith('/api/discord/reactions') ? [{ botUserId: '1111111111', status: 'Waiting for fresh chat', receivedCount: 2, lastOutcome: 'Audience reaction performed <img src=x onerror=alert(1)>' }]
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
        await page.waitForFunction(() => document.getElementById('discord-reaction-status').textContent.includes('2 recent mentions'));
        assert.match(await page.locator('#discord-reaction-status').textContent(), /Audience reaction performed/);
        assert.equal(await page.locator('#discord-reaction-status img').count(), 0);
        assert.match(await page.locator('#youtube-chat-status').textContent(), /Audience reaction performed · 3 audience reactions performed/);
        assert.match(await page.locator('#youtube-chat-diagnostics').textContent(), /youtube block found/);
        assert.match(await page.locator('#youtube-chat-diagnostics').textContent(), /resolve video · HTTP 403/);
        assert.match(await page.locator('#youtube-chat-diagnostics').textContent(), /Enable YouTube Data API v3/);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Can Honduras join/);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Quick reaction · no-response/);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Привет/);
        assert.match(await page.locator('#youtube-topic-reply-status').textContent(), /acknowledgment sent · 1 acknowledgments sent/);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /YouTube reply: sent/);
        assert.equal(await page.locator('#youtube-chat-feed img').count(), 0);
        assert.match(await page.locator('#youtube-chat-feed').textContent(), /Sent to Discord/);
        assert.equal(await page.locator('#replay-feed a[href="/beats?channelKey=polbots&slug=fixture"]').count(), 1);
        assert.equal(await page.locator('#pitch-feed a[href^="/beats"]').count(), 0);
        const card = page.locator('#youtube-chat-status').locator('..');
        fs.mkdirSync('Temp/YouTubeTests', { recursive: true });
        await card.screenshot({ path: 'Temp/YouTubeTests/inbox-desktop.png' });
        await page.setViewportSize({ width: 390, height: 844 });
        await card.screenshot({ path: 'Temp/YouTubeTests/inbox-mobile.png' });
        sample.enabled = false; sample.hasApiKey = true; sample.apiKeyStatusKnown = true;
        sample.collectionStatus = 'Invalid YouTube chat setting ChatClusterIdleSeconds: must be between 10 and 3600 seconds.';
        await page.evaluate(() => document.getElementById('refresh-telemetry')?.click());
        await page.reload();
        await page.waitForFunction(() => document.getElementById('youtube-chat-status').textContent.includes('ChatClusterIdleSeconds'));
        assert.match(await page.locator('#youtube-chat-diagnostics').textContent(), /API key configured/);
        assert.doesNotMatch(await page.locator('#youtube-chat-diagnostics').textContent(), /API key missing/);
        assert.deepEqual(errors, []);
        console.log('PASS: YouTube inbox status, pending/delivered rows, Unicode, escaped viewer text, and desktop/mobile rendering.');
    } finally { if (browser) await browser.close(); server.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
