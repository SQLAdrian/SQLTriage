/* In the name of God, the Merciful, the Compassionate */

/*
 * Behaviour test for the two shipped HTML encoders the markup sink census trusts by name (MarkupSinkCensusTests 4b):
 * escHtml in wwwroot/scripts/queryPlanV2.js and esc in wwwroot/scripts/environmentView.js. Plain Node, no packages.
 * Run by MarkupEncodersScriptTests; by hand: node markupEncoders.test.js [<repo root>]. Prints PASS/FAIL per case and
 * a RESULT line; exits 0 only when every case passed.
 *
 * It needs no product seam: it reads each file, cuts the REAL function declaration out by brace matching and runs it
 * in an empty vm context (no document, no DOM). So a gutted encoder (an identity function, a dropped quote) goes red
 * here even though the census passes any call spelled escHtml( or esc(.
 *
 * INVARIANT (I1, lane bundle-code-hotspots-and-plan-viewer): both encode & < > " ' ; escHtml(null|undefined) is '',
 * anything else String(s); esc keeps its String(s||'') input rule, so esc(0) is ''. U+00A0 passes through raw.
 *
 * Also cut the same way (G3): rowEstimateMismatch and edgeMismatchStyle in queryPlanV2.js, the edge colour and tooltip
 * rule (cases below).
 */
'use strict';

const path = require('path');
const fs = require('fs');
const vm = require('vm');

const repo = process.argv[2] ? path.resolve(process.argv[2]) : path.resolve(__dirname, '..', '..', '..');

let passed = 0, failed = 0;
function pass(name) { passed++; console.log('PASS ' + name); }
function fail(name, why) { failed++; console.log('FAIL ' + name + ': ' + why); }

/** The text of `function <name>(...) { ... }` in file, cut at the brace that closes its body. */
function cutFunction(file, name) {
    const src = fs.readFileSync(file, 'utf8');
    const decl = 'function ' + name + '(';
    const at = src.indexOf(decl);
    if (at < 0) throw new Error('no `' + decl + '` in ' + file);
    if (src.indexOf(decl, at + 1) >= 0) throw new Error('more than one `' + decl + '` in ' + file);
    const open = src.indexOf('{', at);
    let depth = 0;
    for (let k = open; k < src.length; k++) {
        if (src[k] === '{') depth++;
        else if (src[k] === '}' && --depth === 0) return src.slice(at, k + 1);
    }
    throw new Error('unclosed `' + decl + '` in ' + file);
}

/** Runs the cut declaration in an empty context and returns the function. */
function load(file, name) {
    const ctx = {};
    vm.runInNewContext(cutFunction(file, name) + '\nthis.' + name + ' = ' + name + ';', ctx, { filename: file });
    return ctx[name];
}

const cases = [
    // [encoder, input, expected, label]
    ['escHtml', null, '', 'escHtml(null)'],
    ['escHtml', undefined, '', 'escHtml(undefined)'],
    ['escHtml', 0, '0', 'escHtml(0)'],
    ['escHtml', 5, '5', 'escHtml(5)'],
    ['escHtml', 'a"b\'c&<>', 'a&quot;b&#39;c&amp;&lt;&gt;', 'escHtml quotes, ampersand, angle brackets'],
    ['escHtml', '<img src=x onerror=alert(1)>', '&lt;img src=x onerror=alert(1)&gt;', 'escHtml markup'],
    ['escHtml', '&amp;', '&amp;amp;', 'escHtml encodes & first (no double-decode)'],
    ['escHtml', '\u00a0', '\u00a0', 'escHtml U+00A0 passes raw'],
    ['esc', 0, '', 'esc(0)'],
    ['esc', null, '', 'esc(null)'],
    ['esc', undefined, '', 'esc(undefined)'],
    ['esc', 'a"b\'c', 'a&quot;b&#39;c', 'esc quotes'],
    ['esc', 'a&b<c>d', 'a&amp;b&lt;c&gt;d', 'esc ampersand, angle brackets'],
];

const files = {
    escHtml: path.join(repo, 'wwwroot', 'scripts', 'queryPlanV2.js'),
    esc: path.join(repo, 'wwwroot', 'scripts', 'environmentView.js'),
};
const fns = {};
for (const name of Object.keys(files)) {
    try {
        fns[name] = load(files[name], name);
        pass('LOAD ' + name + ' from ' + path.basename(files[name]));
    } catch (e) {
        fail('LOAD ' + name, String(e).split('\n')[0]);
    }
}

for (const c of cases) {
    const fn = fns[c[0]];
    if (!fn) { fail(c[3], c[0] + ' did not load'); continue; }
    let got;
    try {
        got = fn(c[1]);
    } catch (e) {
        fail(c[3], 'threw ' + String(e).split('\n')[0]);
        continue;
    }
    if (got === c[2]) pass(c[3]);
    else fail(c[3], 'got ' + JSON.stringify(got) + ', expected ' + JSON.stringify(c[2]));
}

/*
 * G3 (lane bundle-code-hotspots-and-plan-viewer): the plan viewer's edge colour and tooltip compare a node's actualRows
 * (total over ALL executions) with estimateRows x estimateExecutions (estimateRows is PER execution; missing executions
 * = 1), the rule of the parser's "Row Estimate Mismatch" badge. The REAL rowEstimateMismatch body is cut from
 * queryPlanV2.js as the encoders are. Inputs are the live captures' figures (NEW2022 loop-join node 4, parallel node 5).
 */
const mismatchCases = [
    // [estimateRows, estimateExecutions, actualRows, expected kind or null, label]
    [1.02, 2048, 2048, null, 'inner side of a loop: 2,048 rows over 2,048 executions of 1.02 is no mismatch'],
    [1287, 2574, 3309661, null, 'parallel inner seek: the sum over its threads against rows x executions is no mismatch'],
    [1.02, 1, 2048, 'over', 'an operator run once: 2,048 against 1.02 is over'],
    [1.02, undefined, 2048, 'over', 'missing estimateExecutions counts as 1'],
    [1000, 1, 50, 'under', 'an operator run once: 50 against 1,000 is under'],
    [1.02, 2048, 1, 'under', 'inner side of a loop: 1 row against 2,089 for all executions is under'],
    [100, 1, null, null, 'no runtime counters (actualRows null): nothing to flag'],
    [0, 5, 100, null, 'no estimate: nothing to flag'],
];
let mismatchFn = null;
try {
    mismatchFn = load(files.escHtml, 'rowEstimateMismatch');
    pass('LOAD rowEstimateMismatch from ' + path.basename(files.escHtml));
} catch (e) {
    fail('LOAD rowEstimateMismatch', String(e).split('\n')[0]);
}
for (const c of mismatchCases) {
    if (!mismatchFn) { fail(c[4], 'rowEstimateMismatch did not load'); continue; }
    let got;
    try {
        got = mismatchFn(c[0], c[1], c[2]);
    } catch (e) {
        fail(c[4], 'threw ' + String(e).split('\n')[0]);
        continue;
    }
    const kind = got === null ? null : got.kind;
    if (kind === c[3]) pass(c[4]);
    else fail(c[4], 'got ' + JSON.stringify(got) + ', expected kind ' + JSON.stringify(c[3]));
}
if (mismatchFn) {
    const got = mismatchFn(1.02, 2048, 30000);
    if (got && got.kind === 'over' && Math.abs(got.estAll - 2088.96) < 1e-9) pass('estAll is estimateRows x estimateExecutions');
    else fail('estAll is estimateRows x estimateExecutions', 'got ' + JSON.stringify(got));
}

/*
 * G3 edge (recheck RC1-1): the colour and tooltip the edge INTO a node gets. The REAL edgeMismatchStyle, rowEstimateMismatch
 * and fmt bodies are cut from queryPlanV2.js and run together, so the call's executions argument and the over/under
 * branch are exercised, not only the rule function.
 */
const RED = 'var(--red)', AMBER = 'var(--orange)', NEUTRAL = '#5a5a5a';
const edgeCases = [
    // [targetNode, expected colour, expected tip (null = none), label]
    [{ estimateRows: 1.02, estimateExecutions: 2048, actualRows: 2048 }, NEUTRAL, null,
        'edge: inner seek, 2,048 rows over 2,048 executions of 1.02 is neutral with no tooltip'],
    [{ estimateRows: 1.02, estimateExecutions: 1, actualRows: 2048 }, RED,
        'Estimate (all executions): 1.0200 → Actual: 2.0K (×2008 over)', 'edge: run once, 2,048 against 1.02 is red, over'],
    [{ estimateRows: 1.02, estimateExecutions: 2048, actualRows: 1 }, AMBER,
        'Estimate (all executions): 2.1K → Actual: 1 (×2089 under)', 'edge: inner seek, 1 row against 2,089 for all executions is amber, under'],
    [{ estimateRows: 1000, actualRows: 50 }, AMBER,
        'Estimate (all executions): 1.0K → Actual: 50 (×20 under)', 'edge: missing estimateExecutions counts as 1, amber'],
    [{ estimateRows: 100, estimateExecutions: 1, actualRows: null }, NEUTRAL, null, 'edge: no runtime counters is neutral'],
    [null, NEUTRAL, null, 'edge: no target node is neutral'],
];
let edgeFn = null;
try {
    const ctx = {};
    const src = ['fmt', 'rowEstimateMismatch', 'edgeMismatchStyle'].map(n => cutFunction(files.escHtml, n)).join('\n');
    vm.runInNewContext(src + '\nthis.edgeMismatchStyle = edgeMismatchStyle;', ctx, { filename: files.escHtml });
    edgeFn = ctx.edgeMismatchStyle;
    pass('LOAD edgeMismatchStyle (with fmt, rowEstimateMismatch) from ' + path.basename(files.escHtml));
} catch (e) {
    fail('LOAD edgeMismatchStyle', String(e).split('\n')[0]);
}
for (const c of edgeCases) {
    if (!edgeFn) { fail(c[3], 'edgeMismatchStyle did not load'); continue; }
    let got;
    try {
        got = edgeFn(c[0]);
    } catch (e) {
        fail(c[3], 'threw ' + String(e).split('\n')[0]);
        continue;
    }
    if (got && got.color === c[1] && got.tip === c[2]) pass(c[3]);
    else fail(c[3], 'got ' + JSON.stringify(got) + ', expected ' + JSON.stringify({ color: c[1], tip: c[2] }));
}

/*
 * TRIPWIRE, not a guarantee: it reads CHARACTERS, not structure. The edge drawing must take its colour and tooltip from
 * edgeMismatchStyle (one call, on the edge's target node), and rowEstimateMismatch must be called only inside it, so an
 * inline copy of the old per-execution rule in the edge loop goes red here.
 */
{
    const src = fs.readFileSync(files.escHtml, 'utf8');
    const count = (s) => src.split(s).length - 1;
    const styleCalls = count('edgeMismatchStyle(targetNode)') - 1;   // minus the declaration
    if (styleCalls === 1) pass('tripwire: the edge loop calls edgeMismatchStyle(targetNode) once');
    else fail('tripwire: the edge loop calls edgeMismatchStyle(targetNode) once', 'found ' + styleCalls + ' calls');
    let body = '';
    try { body = cutFunction(files.escHtml, 'edgeMismatchStyle'); } catch (e) { /* the LOAD case above already failed */ }
    const callsOutside = count('rowEstimateMismatch(') - 1 - (body.split('rowEstimateMismatch(').length - 1);
    if (body && callsOutside === 0) pass('tripwire: rowEstimateMismatch is called only inside edgeMismatchStyle');
    else fail('tripwire: rowEstimateMismatch is called only inside edgeMismatchStyle', callsOutside + ' calls outside it');
}

console.log('RESULT: ' + passed + ' passed, ' + failed + ' failed');
process.exit(failed === 0 && passed > 0 ? 0 : 1);
