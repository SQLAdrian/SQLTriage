/* In the name of God, the Merciful, the Compassionate */

/*
 * Layout test for the plan-tree walks of wwwroot/scripts/queryPlanV2.js (the execution plan viewer). Plain Node, no
 * packages. Run by QueryPlanV2LayoutScriptTests; by hand: node queryPlanV2.layout.test.js [<queryPlanV2.js to test>]
 * (default: the repo's own copy). Prints PASS/FAIL per case and a RESULT line; exits 0 only when every case passed.
 *
 * INVARIANT I4 (lane bundle-code-hotspots-and-plan-viewer): computeLayout, shiftSubtree and the collapse toggle's
 * descendant walk are loops, not one call per plan-tree level, and none hangs on a cycle. Reached through the file's
 * test seams (_computeLayout, _shiftSubtree, _descendantsOf). Cases (brief 5.3):
 * - L1 one RelOp; L2 a 300-level chain; L3 one node with 50 children; L4 50 seeded random trees (1-6 children, depth up
 *   to 40); L5 a node reached by two parents: positions and heights IDENTICAL (===) to the frozen recursive version
 *   (queryPlanV2.base-19f55304.js beside this file);
 * - L6 a child map with a cycle: each walk throws an Error (never a hang, never a RangeError);
 * - L7 the collapse walk returns the same ids (as a sorted multiset) as the recursive getDescendants;
 * - STACK a 5,000-level chain under --stack-size=200 in a child process: the new file passes; the oracle FAILS there
 *   (that is what makes the case a real test).
 */
'use strict';

const path = require('path');
const cp = require('child_process');
const shared = require('./queryPlanV2.layout.stack-child.js');

const repo = path.resolve(__dirname, '..', '..', '..');
const fileUnderTest = process.argv[2]
    ? path.resolve(process.argv[2])
    : path.join(repo, 'wwwroot', 'scripts', 'queryPlanV2.js');
const oracleFile = path.join(__dirname, 'queryPlanV2.base-19f55304.js');
const stackChild = path.join(__dirname, 'queryPlanV2.layout.stack-child.js');

let passed = 0, failed = 0;
function pass(name, note) { passed++; console.log('PASS ' + name + (note ? ' (' + note + ')' : '')); }
function fail(name, why) { failed++; console.log('FAIL ' + name + ': ' + why); }
function check(name, fn) {
    try {
        const why = fn();
        if (why === true || why === undefined) pass(name);
        else fail(name, String(why));
    } catch (e) {
        fail(name, 'threw ' + String(e).split('\n')[0]);
    }
}

console.log('file under test: ' + fileUnderTest);
let api = null;
try {
    api = shared.loadPlanViewer(fileUnderTest);
    pass('LOAD test seams');
} catch (e) {
    fail('LOAD', String(e).split('\n')[0]);
}
const oracle = shared.loadOracle(oracleFile);

/** Lays out m from root with both implementations; returns why they differ, or true. */
function same(m, root) {
    const a = {}, b = {};
    const ha = api.computeLayout(root, m, a, 0);
    const hb = oracle.computeLayout(root, m, b, 0);
    if (ha !== hb) return 'height ' + ha + ' vs oracle ' + hb;
    const ka = Object.keys(a).sort(), kb = Object.keys(b).sort();
    if (ka.join(',') !== kb.join(',')) return 'positioned ids differ: ' + ka.length + ' vs oracle ' + kb.length;
    for (const k of ka) {
        if (a[k].x !== b[k].x || a[k].y !== b[k].y) {
            return 'node ' + k + ' at (' + a[k].x + ',' + a[k].y + ') vs oracle (' + b[k].x + ',' + b[k].y + ')';
        }
    }
    // A shift after the layout moves the same nodes the same way.
    api.shiftSubtree(root, m, a, 7, -3.5);
    oracle.shiftSubtree(root, m, b, 7, -3.5);
    for (const k of ka) if (a[k].x !== b[k].x || a[k].y !== b[k].y) return 'after a shift node ' + k + ' differs';
    return true;
}

/** A seeded random tree: 1-6 children per node, depth up to maxDepth, at most maxNodes nodes. */
function randomTree(seed, maxDepth, maxNodes) {
    const r = shared.rng(seed);
    const m = { 0: [] };
    let next = 1;
    const todo = [[0, 0]];
    while (todo.length > 0 && next < maxNodes) {
        const [id, d] = todo.pop();   // depth first, so a tree reaches its depth limit before its node cap
        if (d >= maxDepth) continue;
        const leafChance = d === 0 ? 0 : 0.35;
        if (r() < leafChance) continue;
        const n = 1 + Math.floor(r() * 6);
        for (let k = 0; k < n && next < maxNodes; k++) {
            const c = next++;
            m[id].push(c);
            m[c] = [];
            todo.push([c, d + 1]);
        }
    }
    return m;
}

function sortedIds(a) { return a.map(String).sort().join(','); }

if (api) {
    check('L1 one RelOp, no children', () => same({ 5: [] }, 5));
    check('L2 chain of 300 levels', () => same(shared.chain(300), 0));
    check('L3 one node with 50 children', () => {
        const m = { 0: [] };
        for (let i = 1; i <= 50; i++) { m[0].push(i); m[i] = []; }
        return same(m, 0);
    });
    check('L4 50 seeded random trees (1-6 children, depth up to 40)', () => {
        let deepest = 0;
        for (let s = 1; s <= 50; s++) {
            const m = randomTree(s * 7919, 40, 1500);
            const pos = {};
            api.computeLayout(0, m, pos, 0);
            for (const k of Object.keys(pos)) deepest = Math.max(deepest, pos[k].x / (216));
            const why = same(m, 0);
            if (why !== true) return 'seed ' + s + ': ' + why;
        }
        if (deepest < 20) return 'the random trees are too shallow to test depth: deepest level ' + deepest;
        return true;
    });
    check('L5 a node reached by two parents (repeated child id, no cycle)', () => {
        const m = { 0: [1, 2], 1: [3, 4], 2: [3], 3: [5, 6], 4: [], 5: [], 6: [] };
        const why = same(m, 0);
        if (why !== true) return why;
        const m2 = { 0: [1, 1], 1: [2], 2: [] };
        return same(m2, 0);
    });
    check('L6 a cycle throws an Error from every walk, never hangs', () => {
        const m = { 0: [1], 1: [2], 2: [0] };
        for (const [name, run] of [
            ['computeLayout', () => api.computeLayout(0, m, {}, 0)],
            ['shiftSubtree', () => api.shiftSubtree(0, m, { 0: { x: 0, y: 0 } }, 1, 1)],
            ['descendantsOf', () => api.descendantsOf(0, m)],
        ]) {
            let threw = null;
            try { run(); } catch (e) { threw = e; }
            if (!threw) return name + ' returned on a cycle';
            if (threw instanceof RangeError || !/cycle/.test(String(threw.message))) return name + ' threw ' + String(threw);
        }
        const self = { 4: [4] };
        try { api.computeLayout(4, self, {}, 0); return 'computeLayout returned on a self-loop'; } catch (e) { /* expected */ }
        return true;
    });
    check('L7 the collapse walk returns the same ids as the recursive getDescendants', () => {
        const trees = [{ 5: [] }, shared.chain(200), { 0: [1, 2], 1: [3, 4], 2: [3], 3: [5, 6], 4: [], 5: [], 6: [] }];
        for (let s = 1; s <= 20; s++) trees.push(randomTree(s * 104729, 30, 800));
        for (let t = 0; t < trees.length; t++) {
            const m = trees[t];
            for (const root of Object.keys(m).slice(0, 25).map(Number)) {
                const a = sortedIds(api.descendantsOf(root, m));
                const b = sortedIds(oracle.descendantsOf(root, m));
                if (a !== b) return 'tree ' + t + ' root ' + root + ': ' + a.slice(0, 60) + ' vs oracle ' + b.slice(0, 60);
            }
        }
        return true;
    });
}

// ── STACK (row 2): a 5,000-level chain in a child on a small stack; the oracle must fail there ──
function stackRun(mode, file) {
    return cp.spawnSync(process.execPath, ['--stack-size=200', stackChild, mode, file],
        { encoding: 'utf8', timeout: 45000 });
}
check('STACK new file: 5,000-level chain under --stack-size=200', () => {
    const r = stackRun('queryPlanV2.js', fileUnderTest);
    const last = ((r.stdout || '') + (r.stderr || '')).trim().split('\n').pop();
    if (r.error) return 'child did not finish: ' + r.error.message;
    if (r.status !== 0) return 'child exited ' + r.status + ': ' + last;
    if (!/^STACK OK/m.test(r.stdout)) return 'child exited 0 without STACK OK: ' + last;
    return true;
});
check('STACK oracle control: the recursive version fails the same case', () => {
    const r = stackRun('oracle', oracleFile);
    if (r.error) return 'child did not finish: ' + r.error.message;
    if (r.status === 0) return 'the recursive oracle passed a 5,000-level chain on --stack-size=200: the STACK case proves nothing';
    return true;
});

console.log('RESULT: ' + passed + ' passed, ' + failed + ' failed');
process.exit(failed === 0 && passed > 0 ? 0 : 1);
