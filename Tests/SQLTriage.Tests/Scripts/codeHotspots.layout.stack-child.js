/* In the name of God, the Merciful, the Compassionate */

/*
 * The small-stack half of codeHotspots.layout.test.js, and the helpers both halves share.
 *
 * Run as a child: node --stack-size=200 --max-old-space-size=512 codeHotspots.layout.stack-child.js <codeHotspots.js>
 * It lays out 5,000 equal tiles (the recursive layout overflows from about 1,050 tiles on this stack; measured 2026-11-19, Node 24.13), then 100,000 tiles
 * of each of three shapes (equal, one huge plus a tail, Zipf skew). It prints "STACK OK ..." and exits 0, or prints
 * "STACK FAIL <case>: <error>" and exits 1. The 5,000 case runs first, so a recursive layout fails there and is
 * never run at 100,000 (that aborts the process on heap, not on stack).
 *
 * Required by the parent for loadLayout, shape and the rectangles; it runs only when started directly.
 */
'use strict';

const fs = require('fs');
const vm = require('vm');

/** Loads a codeHotspots.js in a stub window (no document), returning its window.codeHotspots. */
function loadLayout(file) {
    const src = fs.readFileSync(file, 'utf8');
    const ctx = { window: {}, document: undefined };
    vm.runInNewContext(src, ctx, { filename: file });
    const api = ctx.window.codeHotspots;
    if (!api || typeof api._squarify !== 'function') throw new Error('no window.codeHotspots._squarify in ' + file);
    return api;
}

/** A seeded generator (mulberry32), so every run sees the same values. */
function rng(seed) {
    let s = seed >>> 0;
    return function () {
        s = (s + 0x6D2B79F5) >>> 0;
        let t = s;
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}

/** n nodes of one shape, sorted largest first as render hands them to squarify. */
function shape(kind, n, seed) {
    const r = rng(seed === undefined ? 12345 : seed);
    const a = [];
    for (let k = 0; k < n; k++) {
        let v;
        if (kind === 'equal') v = 7;
        else if (kind === 'zipf') v = 1e6 / (k + 1);
        else if (kind === 'huge') v = k === 0 ? 1e9 : 1;
        else if (kind === 'rand') v = r() * 1000 + 0.001;
        else if (kind === 'ties') v = Math.floor(r() * 5) + 1;
        else throw new Error('unknown shape ' + kind);
        a.push({ id: kind + ':' + k, name: kind + ' ' + k, kind: 'obj', value: v });
    }
    a.sort(function (x, y) { return y.value - x.value; });
    return a;
}

const RECT = { x: 0, y: 0, w: 1600, h: 700 };

function runChild(file) {
    const api = loadLayout(file);
    const cases = [['equal', 5000], ['equal', 100000], ['huge', 100000], ['zipf', 100000]];
    for (const c of cases) {
        let out;
        try {
            out = api._squarify(shape(c[0], c[1]), RECT);
        } catch (e) {
            console.log('STACK FAIL ' + c[0] + ' ' + c[1] + ': ' + String(e).split('\n')[0]);
            process.exit(1);
        }
        if (!out || out.length !== c[1]) {
            console.log('STACK FAIL ' + c[0] + ' ' + c[1] + ': ' + (out ? out.length : 'no') + ' rectangles, expected ' + c[1]);
            process.exit(1);
        }
    }
    console.log('STACK OK: 5,000 equal and 100,000 of equal, huge, zipf laid out under --stack-size=200');
    process.exit(0);
}

module.exports = { loadLayout: loadLayout, rng: rng, shape: shape, RECT: RECT };

if (require.main === module) runChild(process.argv[2]);
