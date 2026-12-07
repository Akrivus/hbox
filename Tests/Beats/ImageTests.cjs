const { test } = require('node:test');
const assert = require('node:assert/strict');
const renderer = require('../../Assets/StreamingAssets/beats.js');
const context = { font: '', measureText: text => ({ width: [...text].length * 18 }) };
test('wraps long words and preserves Unicode and explicit newlines', () => {
    const text = 'Привет 🌍\n' + 'x'.repeat(200);
    const rows = renderer.wrap(context, text);
    assert.ok(rows.length > 4);
    assert.equal(rows.flat().map(run => run.text).join(''), text.replace('\n', ''));
    for (const row of rows) for (const run of row) assert.ok(run.x + context.measureText(run.text).width <= 792);
});
test('stage directions are italic and dialogue stays intact', () => {
    const rows = renderer.wrap(context, '*leans in* Read it. **Now.**');
    const runs = rows.flat();
    assert.equal(runs.map(run => run.text).join(''), 'leans in Read it. Now.');
    assert.equal(runs.find(run => run.text === 'leans').italic, true);
    assert.equal(runs.find(run => run.text === 'Read').italic, false);
    assert.equal(runs.find(run => run.text === 'Now.').bold, true);
});
test('render height contains every line and refuses oversized images', () => {
    const calls = [];
    const ctx = { ...context, fillRect() {}, save() {}, beginPath() {}, arc() {}, clip() {}, drawImage() {}, restore() {}, fillText(text,x,y) { calls.push({text,x,y}); } };
    const canvas = { getContext: () => ctx };
    const beat = { channelKey: 'polbots', lines: [{ speaker: 'Britain', sentiment: 'Neutral', text: 'Read it.' }] };
    renderer.render(canvas, beat, new Map([['Britain\nNeutral', {}]]));
    assert.equal(canvas.width, 960);
    assert.ok(calls.every(call => call.y < canvas.height));
    beat.lines = Array.from({ length: 100 }, () => ({ speaker: 'Britain', text: 'x'.repeat(800) }));
    assert.throws(() => renderer.render(canvas, beat, new Map()), /too tall/);
});
