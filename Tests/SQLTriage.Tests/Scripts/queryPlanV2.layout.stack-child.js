/* In the name of God, the Merciful, the Compassionate */

/*
 * The small-stack half of queryPlanV2.layout.test.js, and the helpers both halves share.
 *
 * Run as a child: node --stack-size=200 queryPlanV2.layout.stack-child.js <queryPlanV2.js | oracle> <file>
 * It lays out a 5,000-level chain (nested Compute Scalars: one child per level), shifts it and lists its descendants,
 * through the file's test seams (mode queryPlanV2.js) or the frozen recursive oracle (mode oracle). It prints
 * "STACK OK ..." and exits 0, or "STACK FAIL <step>: <error>" and exits 1. The recursive base overflowed from a
 *
 * Required by the parent for loadPlanViewer, chain and the tree builders; it runs only when started directly.
 */
'use strict';

const fs = require('fs');
const vm = require('vm');

/** Loads a queryPlanV2.js in a stub window (no document) and returns its window.queryPlanInteropV2 test seams. */
function loadPlanViewer(file) {
    const src = fs.readFileSync(file, 'utf8');
    const ctx = { window: {}, document: undefined };
    vm.runInNewContext(src, ctx, { filename: file });
    const api = ctx.window.queryPlanInteropV2;
    if (!api || typeof api._computeLayout !== 'function' || typeof api._shiftSubtree !== 'function'
        || typeof api._descendantsOf !== 'function') {
        throw new Error('no window.queryPlanInteropV2._computeLayout/_shiftSubtree/_descendantsOf in ' + file);
    }
    return { computeLayout: api._computeLayout, shiftSubtree: api._shiftSubtree, descendantsOf: api._descendantsOf };
}

/** The frozen recursive version, in the same shape. */
function loadOracle(file) {
    const o = require(file);
    return { computeLayout: o.computeLayout, shiftSubtree: o.shiftSubtree, descendantsOf: o.getDescendantsOf };
}

/** A seeded generator (mulberry32), so every run sees the same trees. */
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

/** A chain 0 -> 1 -> ... -> depth-1: the child map the viewer builds for nested Compute Scalars. */
function chain(depth) {
    const m = {};
    for (let i = 0; i < depth; i++) m[i] = i + 1 < depth ? [i + 1] : [];
    return m;
}

function runChild(mode, file) {
    let impl;
    try {
        impl = mode === 'oracle' ? loadOracle(file) : loadPlanViewer(file);
    } catch (e) {
        console.log('STACK FAIL load: ' + String(e).split('\n')[0]);
        process.exit(1);
    }
    const m = chain(5000);
    const pos = {};
    try {
        impl.computeLayout(0, m, pos, 0);
        impl.shiftSubtree(0, m, pos, 3, 5);
        const d = impl.descendantsOf(0, m);
        if (d.length !== 4999) throw new Error(d.length + ' descendants, expected 4999');
    } catch (e) {
        console.log('STACK FAIL chain 5000: ' + String(e).split('\n')[0]);
        process.exit(1);
    }
    if (Object.keys(pos).length !== 5000) {
        console.log('STACK FAIL chain 5000: ' + Object.keys(pos).length + ' positions, expected 5000');
        process.exit(1);
    }
    console.log('STACK OK: a 5,000-level chain laid out, shifted and walked under --stack-size=200 (' + mode + ')');
    process.exit(0);
}

module.exports = { loadPlanViewer: loadPlanViewer, loadOracle: loadOracle, rng: rng, chain: chain };

if (require.main === module) runChild(process.argv[2], process.argv[3]);
