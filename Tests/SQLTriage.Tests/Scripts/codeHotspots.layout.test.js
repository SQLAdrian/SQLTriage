/* In the name of God, the Merciful, the Compassionate */

/*
 * Layout and tile-cap test for wwwroot/scripts/codeHotspots.js (the Code Hotspots treemap). Plain Node, no packages.
 * Run by CodeHotspotsTreemapScriptTests; by hand: node codeHotspots.layout.test.js [<codeHotspots.js to test>]
 * (default: the repo's own copy, found from this file's folder). Prints PASS/FAIL per case and a RESULT line;
 * exits 0 only when every case passed.
 *
 * INVARIANTS (lane code-hotspots-treemap-overflows-the-stack-on-many-tiles, 2026-11-19):
 * - the layout finishes for any tile count in flat stack depth (STACK: a child under --stack-size=200; T4, T5);
 * - the loop returns the SAME rectangles as the frozen recursive version (G1-G8, === on node, x, y, w, h, order;
 *   oracle: codeHotspots.base-e94f9ff1.js beside this file);
 * - render draws at most the 100 largest tiles plus ONE "N more" tile drawn last (T1-T3, T8), skips values that
 *   are not finite and positive (T6), and the "more" tile opens nothing.
 * T4 and T5 run 100,000 tiles in this process ONLY after STACK passed: a recursive layout at 100,000 aborts the
 * process on heap, so it is never run there.
 */
'use strict';

const path = require('path');
const fs = require('fs');
const vm = require('vm');
const cp = require('child_process');
const shared = require('./codeHotspots.layout.stack-child.js');
const oracle = require('./codeHotspots.base-e94f9ff1.js');

const repo = path.resolve(__dirname, '..', '..', '..');
const fileUnderTest = process.argv[2]
    ? path.resolve(process.argv[2])
    : path.join(repo, 'wwwroot', 'scripts', 'codeHotspots.js');
const stackChild = path.join(__dirname, 'codeHotspots.layout.stack-child.js');
const shape = shared.shape;
const R = shared.RECT;
const TALL = { x: 0, y: 0, w: 300, h: 900 };
const WIDE = { x: 0, y: 0, w: 900, h: 300 };

let passed = 0, failed = 0;
function pass(name, note) { passed++; console.log('PASS ' + name + (note ? ' (' + note + ')' : '')); }
function fail(name, why) { failed++; console.log('FAIL ' + name + ': ' + why); }
function check(name, fn) {
    try {
        const why = fn();
        if (why === true || why === undefined) pass(name);
        else if (typeof why === 'object' && why.note) pass(name, why.note);
        else fail(name, String(why));
    } catch (e) {
        fail(name, 'threw ' + String(e).split('\n')[0]);
    }
}

console.log('file under test: ' + fileUnderTest);
let api;
try {
    api = shared.loadLayout(fileUnderTest);
} catch (e) {
    fail('LOAD', String(e).split('\n')[0]);
}

// ── a DOM just big enough for render(): elements, a fragment, the window's resize hook, queued timers ──
function loadWithDom(file, W, H) {
    function el(tag) {
        const e = {
            tagName: tag, children: [], style: {}, dataset: {}, listeners: {}, className: '', textContent: '', _html: '',
            appendChild: function (c) {
                if (c.isFragment) { for (const k of c.children) this.children.push(k); c.children = []; }
                else this.children.push(c);
                return c;
            },
            addEventListener: function (t, f) { (this.listeners[t] = this.listeners[t] || []).push(f); },
        };
        Object.defineProperty(e, 'innerHTML', {
            get: function () { return e._html; },
            set: function (v) { e._html = v; e.children = []; },
        });
        return e;
    }
    const container = el('div');
    container.clientWidth = W; container.clientHeight = H;
    const document = {
        body: el('body'),
        createElement: el,
        createDocumentFragment: function () { const f = el('#fragment'); f.isFragment = true; return f; },
        getElementById: function (id) { return id === 'hot-treemap' ? container : null; },
    };
    const windowListeners = {};
    const timers = [];
    const ctx = {
        document: document,
        window: {
            innerWidth: 1920, innerHeight: 1080,
            addEventListener: function (t, f) { (windowListeners[t] = windowListeners[t] || []).push(f); },
            removeEventListener: function () { },
        },
        setTimeout: function (f) { timers.push(f); return timers.length; },
        clearTimeout: function () { },
    };
    vm.runInNewContext(fs.readFileSync(file, 'utf8'), ctx, { filename: file });
    const calls = [];
    const dotnetRef = { invokeMethodAsync: function () { calls.push(Array.prototype.slice.call(arguments)); } };
    const ch = ctx.window.codeHotspots;
    ch.init('hot-treemap', dotnetRef);
    return {
        api: ch, container: container, calls: calls,
        render: function (nodes) { ch.render('hot-treemap', nodes, 'cpu'); },
        resize: function () {
            (windowListeners.resize || []).forEach(function (f) { f(); });
            while (timers.length) timers.shift()();
        },
    };
}

function sameRects(a, b) {
    if (a.length !== b.length) return 'length ' + a.length + ' vs ' + b.length;
    for (let i = 0; i < a.length; i++) {
        const p = a[i], q = b[i];
        if (p.node !== q.node || p.x !== q.x || p.y !== q.y || p.w !== q.w || p.h !== q.h)
            return 'rectangle ' + i + ' differs: tip {' + [p.x, p.y, p.w, p.h] + '} base {' + [q.x, q.y, q.w, q.h] + '}';
    }
    return true;
}

function golden(name, items, rect) {
    check(name, function () {
        if (typeof items === 'function') items = items();
        let base;
        try { base = oracle.squarify(items, rect); }
        catch (e) { return 'ORACLE OVERFLOW ' + String(e).split('\n')[0] + ' (the frozen layout cannot run this input; shrink it)'; }
        const tip = api._squarify(items, rect);
        const same = sameRects(tip, base);
        return same === true ? { note: tip.length + ' rectangles identical' } : same;
    });
}

function seededShuffle(a, seed) {
    const r = shared.rng(seed), out = a.slice();
    for (let i = out.length - 1; i > 0; i--) { const j = Math.floor(r() * (i + 1)); const t = out[i]; out[i] = out[j]; out[j] = t; }
    return out;
}

function tilesOf(dom) { return dom.container.children; }
function isMore(t) { return t.className === 'hot-tile hot-tile-more'; }

if (api) {
    // ── STACK (rows 4, 10-12): a child process on a small stack ──
    let loopProved = false;
    check('STACK small stack: 5,000 then 100,000 tiles under --stack-size=200', function () {
        const r = cp.spawnSync(process.execPath,
            ['--stack-size=200', '--max-old-space-size=512', stackChild, fileUnderTest],
            { timeout: 30000, encoding: 'utf8' });
        const out = ((r.stdout || '') + (r.stderr || '')).trim().split('\n').filter(Boolean);
        const last = out.length ? out[out.length - 1].slice(0, 200) : '(no output)';
        if (r.error) return 'child did not run: ' + r.error.message;
        if (r.status !== 0) return 'child exit ' + r.status + (r.signal ? ' signal ' + r.signal : '') + ': ' + last;
        if (!/^STACK OK/m.test(r.stdout)) return 'child exited 0 without STACK OK: ' + last;
        loopProved = true;
        return true;
    });

    // ── goldens: the loop against the frozen recursive layout ──
    golden('G1 equal values 2,000', shape('equal', 2000), R);
    golden('G2 Zipf skew 2,000', shape('zipf', 2000), R);
    golden('G3 one huge + tail 1,000', shape('huge', 1000), R);
    golden('G4 random uniform 1,500 (seed 12345)', shape('rand', 1500), R);
    [1, 2, 3, 7].forEach(function (n) {
        golden('G5 Zipf n=' + n + ' tall', shape('zipf', n), TALL);
        golden('G5 Zipf n=' + n + ' wide', shape('zipf', n), WIDE);
        golden('G5 equal n=' + n + ' wide', shape('equal', n), WIDE);
    });
    golden('G6 101-item capped input (3,000 Zipf)', function () { return api._capTiles(shape('zipf', 3000), 100); }, R);
    golden('G7 unsorted 1,500 (seeded shuffle)', seededShuffle(shape('rand', 1500), 777), R);
    const g8 = shape('ties', 50, 99).map(function (n, i) { return i % 7 === 3 ? { id: n.id, value: 0 } : n; });
    golden('G8 fifty values with zeros and ties, unfiltered, interleaved', seededShuffle(g8, 4242), R);
    golden('G8 fifty values with zeros and ties, unfiltered, sorted', g8.slice().sort(function (a, b) { return b.value - a.value; }), R);

    // ── T1 (row 1): nothing to draw ──
    check('T1 empty: _capTiles([]) and _squarify([]) are empty; render says No data.', function () {
        if (api._capTiles([], 100).length !== 0) return '_capTiles([]) not empty';
        if (api._squarify([], R).length !== 0) return '_squarify([]) not empty';
        const dom = loadWithDom(fileUnderTest, 1600, 700);
        dom.render([]);
        if (dom.container.innerHTML.indexOf('No data.') < 0) return 'empty list did not render No data.';
        dom.render([{ id: 'a', value: 0 }, { id: 'b', value: 0 }]);
        if (dom.container.innerHTML.indexOf('No data.') < 0) return 'all-zero list did not render No data.';
        return true;
    });

    // ── T2 (row 2): 1 to 100 tiles are drawn as before, no "more" tile ──
    check('T2 1, 37 and 100 tiles: all drawn, same nodes, no more tile', function () {
        for (const n of [1, 37, 100]) {
            const data = shape('zipf', n);
            const capped = api._capTiles(data, 100);
            if (capped.length !== n) return n + ' tiles capped to ' + capped.length;
            for (let i = 0; i < n; i++) if (capped[i] !== data[i]) return 'node ' + i + ' replaced at n=' + n;
            const dom = loadWithDom(fileUnderTest, 1600, 700);
            dom.render(seededShuffle(data, n));
            const tiles = tilesOf(dom);
            if (tiles.length !== n) return n + ' tiles drew ' + tiles.length;
            if (tiles.some(isMore)) return 'a more tile at n=' + n;
        }
        return true;
    });

    // ── T3 (row 3): 5,000 tiles: the 100 largest plus one "4900 more" tile, drawn last ──
    check('T3 5,000 tiles: 100 largest + "4900 more", drawn last, same rectangles as the base on that input', function () {
        const data = shape('zipf', 5000);
        const dom = loadWithDom(fileUnderTest, 1600, 700);
        dom.render(seededShuffle(data, 5));
        const tiles = tilesOf(dom);
        if (tiles.length !== 101) return 'drew ' + tiles.length + ' tiles, expected 101';
        for (let i = 0; i < 100; i++) {
            if (tiles[i].dataset.id !== data[i].id) return 'tile ' + i + ' is ' + tiles[i].dataset.id + ', expected ' + data[i].id;
            if (isMore(tiles[i])) return 'tile ' + i + ' is a more tile';
        }
        const more = tiles[100];
        if (!isMore(more)) return 'last tile class is "' + more.className + '"';
        if (more.dataset.kind !== 'more' || more.dataset.name !== '4900 more') return 'more tile is ' + more.dataset.kind + ' "' + more.dataset.name + '"';
        if (more.listeners.click) return 'the more tile has a click handler';
        let rest = 0, total = 0;
        for (let i = 0; i < data.length; i++) { total += data[i].value; if (i >= 100) rest += data[i].value; }
        const capped = api._capTiles(data, 100);
        const m = capped[100];
        if (m.value !== rest) return 'more value ' + m.value + ', expected the sum of the rest ' + rest;
        if (m.id !== '' || m.color !== '#475569') return 'more id/color ' + JSON.stringify([m.id, m.color]);
        const tip = '4900 smaller items not drawn, ' + (rest / total * 100).toFixed(1) + '% of the total';
        if (m.tip !== tip) return 'tip "' + m.tip + '", expected "' + tip + '"';
        const rects = api._squarify(capped, { x: 0, y: 0, w: 1600, h: 700 });
        const same = sameRects(rects, oracle.squarify(capped, { x: 0, y: 0, w: 1600, h: 700 }));
        if (same !== true) return 'capped rectangles differ from the base: ' + same;
        for (let i = 0; i < rects.length; i++)
            if (tiles[i].style.left !== rects[i].x + 'px' || tiles[i].style.top !== rects[i].y + 'px') return 'tile ' + i + ' is not at its rectangle';
        // a normal tile still drills
        tiles[0].listeners.click[0]();
        if (dom.calls.length !== 1 || dom.calls[0][0] !== 'OnTileClicked') return 'a normal tile click did not call OnTileClicked';
        return true;
    });

    check('T3 101 tiles: 100 + "1 more"; percent prints <0.1, >99.9 and one decimal', function () {
        const c = api._capTiles(shape('equal', 101), 100);
        if (c.length !== 101 || c[100].name !== '1 more') return '101 equal capped to ' + c.length + ' last "' + (c[100] || {}).name + '"';
        const tiny = [];
        for (let i = 0; i < 100; i++) tiny.push({ id: 'b' + i, value: 1e9 });
        tiny.push({ id: 's', value: 1 });
        const t1 = api._capTiles(tiny, 100)[100].tip;
        if (t1 !== '1 smaller items not drawn, <0.1% of the total') return 'tiny rest tip "' + t1 + '"';
        const flat = shape('equal', 300100);
        const t2 = api._capTiles(flat, 100)[100];
        if (t2.tip !== '300000 smaller items not drawn, >99.9% of the total' || t2.name !== '300000 more') return 'large rest "' + t2.name + '" "' + t2.tip + '"';
        const third = [];
        for (let i = 0; i < 100; i++) third.push({ id: 'a' + i, value: 10 });
        for (let i = 0; i < 100; i++) third.push({ id: 'z' + i, value: 5 });
        const t3 = api._capTiles(third, 100)[100].tip;
        if (t3 !== '100 smaller items not drawn, 33.3% of the total') return 'one-third tip "' + t3 + '"';
        return true;
    });

    // ── T6 (rows 5, 6): zero, negative, NaN, infinite and missing values are not drawn ──
    check('T6 zero, negative, NaN, +/-Infinity, null node: filtered, rectangles finite', function () {
        const dom = loadWithDom(fileUnderTest, 1600, 700);
        dom.render([{ id: 'a', value: 5 }, { id: 'z', value: 0 }, { id: 'n', value: -3 }, { id: 'nan', value: NaN },
            { id: 'inf', value: Infinity }, { id: 'ninf', value: -Infinity }, null, { id: 'u' }, { id: 'b', value: 2 }]);
        const tiles = tilesOf(dom);
        const ids = tiles.map(function (t) { return t.dataset.id; }).join(',');
        if (ids !== 'a,b') return 'drew ' + ids + ', expected a,b';
        for (const t of tiles)
            for (const k of ['left', 'top', 'width', 'height'])
                if (!isFinite(parseFloat(t.style[k]))) return 'tile ' + t.dataset.id + ' ' + k + ' = ' + t.style[k];
        return true;
    });

    // ── T8 (row 16): a resize re-render caps the RAW list again (lastNodes is never the capped list) ──
    check('T8 resize re-render: still 101 tiles and "4900 more"', function () {
        const dom = loadWithDom(fileUnderTest, 1600, 700);
        dom.render(shape('zipf', 5000));
        dom.container.clientWidth = 1200;
        dom.resize();
        const tiles = tilesOf(dom);
        if (tiles.length !== 101) return 'after resize ' + tiles.length + ' tiles';
        const mores = tiles.filter(isMore);
        if (mores.length !== 1 || mores[0].dataset.name !== '4900 more') return 'after resize the more tiles are ' + mores.map(function (t) { return t.dataset.name; }).join('|');
        return true;
    });

    // ── T4, T5 (rows 4, 10-12): 100,000 tiles, only once STACK proved the layout is a loop ──
    if (!loopProved) {
        fail('T4 render 100,000 tiles', 'not run: STACK failed, and a recursive layout must not run 100,000 tiles here');
        fail('T5 _squarify 100,000 tiles timing', 'not run: STACK failed');
    } else {
        check('T4 render 100,000 tiles: 101 drawn, no error', function () {
            const dom = loadWithDom(fileUnderTest, 1600, 700);
            dom.render(seededShuffle(shape('rand', 100000), 9));
            const tiles = tilesOf(dom);
            if (tiles.length !== 101) return 'drew ' + tiles.length;
            if (tiles[100].dataset.name !== '99900 more') return 'last tile "' + tiles[100].dataset.name + '"';
            return true;
        });
        ['equal', 'huge', 'zipf'].forEach(function (k) {
            check('T5 _squarify 100,000 ' + k + ' under 10,000 ms each run (stated bound 2,000 ms)', function () {
                const data = shape(k, 100000), ts = [];
                for (let run = 0; run < 5; run++) {
                    const t0 = process.hrtime.bigint();
                    const out = api._squarify(data, { x: 0, y: 0, w: 1600, h: 700 });
                    const ms = Number(process.hrtime.bigint() - t0) / 1e6;
                    ts.push(ms);
                    if (out.length !== 100000) return out.length + ' rectangles';
                    if (ms >= 10000) return 'run ' + run + ' took ' + ms.toFixed(0) + ' ms';
                }
                ts.sort(function (a, b) { return a - b; });
                return { note: 'median ' + ts[2].toFixed(1) + ' ms, max ' + ts[4].toFixed(1) + ' ms' };
            });
        });
    }
}

console.log('RESULT: ' + passed + ' passed, ' + failed + ' failed');
process.exit(failed === 0 && passed > 0 ? 0 : 1);
