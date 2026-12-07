// node --test tests/js: the detection of "Skip YouTube repeats" (src/BrowseDesk.App/Assets/youtube-skip-repeats.js).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/BrowseDesk.App/Assets/youtube-skip-repeats.js', import.meta.url), 'utf8');
const context = vm.createContext({});
vm.runInContext(source, context);
const { parseTracklist, repeatStart } = context.__browseDeskSkipRepeatsLogic;

const hms = (h, m, s) => h * 3600 + m * 60 + s;
const DURATION = hms(3, 6, 29); // the video in the screenshot

// 30 songs of about 3 minutes: the first pass takes half of the video.
function tracklist(count, length, numbered = false) {
    const lines = [];
    for (let i = 0; i < count; i++) {
        const t = i * length;
        const stamp = `${Math.floor(t / 3600)}:${String(Math.floor(t / 60) % 60).padStart(2, '0')}:${String(t % 60).padStart(2, '0')}`;
        lines.push(numbered ? `${i + 1}. Song ${i} (${stamp})` : `${stamp} Artist ${i} - Song ${i}`);
    }
    return lines;
}

test('parses timestamps in the usual tracklist formats', () => {
    const entries = parseTracklist(['Tracklist:', '0:00 Fast Lane', '3:12 - Night Drive', '1. Neon (6:40)', '1:02:03 | Last one', 'no stamp here', 'https://example.com'].join('\n'), DURATION);
    assert.deepEqual([...entries.map(e => e.time)], [0, 192, 400, 3723]);
    assert.equal(entries[0].title, 'Fast Lane');
    assert.equal(entries[2].title, '1. Neon');
});

test('a tracklist that ends before the middle: the repeat starts at the middle', () => {
    const length = Math.floor(DURATION / 2 / 30); // 186 s
    const entries = parseTracklist(tracklist(30, length).join('\n'), DURATION);
    assert.equal(repeatStart(entries, DURATION), DURATION / 2);
});

test('the same songs listed again: the repeat starts at the first song listed twice', () => {
    const first = tracklist(10, 300);
    const second = first.map((line, i) => line.replace(/^[\d:]+/, `${Math.floor((3000 + i * 300) / 3600)}:${String(Math.floor((3000 + i * 300) / 60) % 60).padStart(2, '0')}:00`));
    const entries = parseTracklist([...first, ...second].join('\n'), 6000);
    assert.equal(repeatStart(entries, 6000), 3000);
});

test('a tracklist that covers the whole video is not a repeat', () => {
    const entries = parseTracklist(tracklist(60, Math.floor(DURATION / 60)).join('\n'), DURATION);
    assert.equal(repeatStart(entries, DURATION), null);
});

test('a tracklist that stops long before the middle is not taken for a repeat', () => {
    const entries = parseTracklist(tracklist(10, 180).join('\n'), DURATION); // 30 minutes listed of 3 hours
    assert.equal(repeatStart(entries, DURATION), null);
});

test('short videos, live streams and short lists are left alone', () => {
    const entries = parseTracklist(tracklist(8, 60).join('\n'), 16 * 60);
    assert.equal(repeatStart(entries, 16 * 60), null);
    assert.equal(repeatStart(entries, Infinity), null);
    assert.equal(repeatStart(entries.slice(0, 3), DURATION), null);
});

test('chapter positions without titles use the middle rule', () => {
    const entries = Array.from({ length: 30 }, (_, i) => ({ time: i * 186, title: '' }));
    assert.equal(repeatStart(entries, DURATION), DURATION / 2);
});
