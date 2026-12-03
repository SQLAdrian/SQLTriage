/* In the name of God, the Merciful, the Compassionate */

/**
 * Query Plan V2 renderer.
 *
 * Consumes the JSON graph produced by ExecutionPlanParser.cs and renders
 * a horizontal tree (root left, leaves right) using absolutely-positioned
 * div nodes and an SVG edge layer — exactly the SSMS reading direction.
 *
 * This is the only plan renderer. The earlier renderer and its scripts were
 * removed, so there is no fallback to switch to.
 */
window.queryPlanInteropV2 = (function () {
    'use strict';

    // ── Helpers ──────────────────────────────────────────────────────────────
    // Encodes & < > " ' (I1: safe in element text and in a quoted non-event, non-URL attribute). null and
    // undefined give ''; anything else is String(s). Guard: MarkupEncodersScriptTests.
    function escHtml(s) {
        if (s === null || s === undefined) return '';
        return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    // Clipboard helper — falls back to textarea trick when Clipboard API is unavailable
    // (non-secure context: LAN server mode accessed over plain HTTP)
    function copyToClipboard(text) {
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).catch(() => clipboardFallback(text));
        } else {
            clipboardFallback(text);
        }
    }
    function clipboardFallback(text) {
        const ta = document.createElement('textarea');
        ta.value = text;
        ta.style.cssText = 'position:fixed;top:0;left:0;opacity:0;';
        document.body.appendChild(ta);
        ta.focus();
        ta.select();
        try { document.execCommand('copy'); } catch (_) {}
        document.body.removeChild(ta);
    }

    // ── Layout constants ──────────────────────────────────────────────────────
    const NODE_W = 144;   // node box width
    const NODE_H = 70;    // node box height
    const H_GAP  = 72;    // horizontal gap between tree depth levels
    const V_GAP  = 14;    // vertical gap between sibling subtrees
    const PAD    = 24;    // canvas padding

    // ── Icon map (LogicalOp/PhysicalOp → qp-icon-* CSS class suffix) ─────────
    // Keys must match the exact PhysicalOp/LogicalOp strings from showplan XML.
    // Values must match the suffix used in qp.css (e.g. qp-icon-ClusteredIndexScan).
    const ICON_MAP = {
        'Clustered Index Scan':      'ClusteredIndexScan',
        'Clustered Index Seek':      'ClusteredIndexSeek',
        'Clustered Index Delete':    'ClusteredIndexDelete',
        'Clustered Index Insert':    'ClusteredIndexInsert',
        'Clustered Index Update':    'ClusteredIndexUpdate',
        'Clustered Index Merge':     'ClusteredIndexMerge',
        'Index Scan':                'IndexScan',
        'Index Seek':                'IndexSeek',
        'Index Delete':              'IndexDelete',
        'Index Insert':              'IndexInsert',
        'Index Update':              'IndexUpdate',
        'Table Scan':                'TableScan',
        'Table Delete':              'TableDelete',
        'Table Insert':              'TableInsert',
        'Table Update':              'TableUpdate',
        'Key Lookup':                'KeyLookup',
        'RID Lookup':                'RIDLookup',
        'Hash Match':                'HashMatch',
        'Hash Aggregate':            'HashMatch',
        'Nested Loops':              'NestedLoops',
        'Merge Join':                'MergeJoin',
        'Sort':                      'Sort',
        'Stream Aggregate':          'StreamAggregate',
        'Compute Scalar':            'ComputeScalar',
        'Filter':                    'Filter',
        'Top':                       'Top',
        'Result':                    'Result',
        'Select':                    'Result',
        'Concatenation':             'Concatenation',
        'Parallelism':               'Parallelism',
        'Bitmap':                    'Bitmap',
        'Table Spool':               'Spool',
        'Index Spool':               'Spool',
        'Lazy Spool':                'Spool',
        'Eager Spool':               'Spool',
        'Assert':                    'Assert',
        'Constant Scan':             'ConstantScan',
        'Remote Query':              'RemoteQuery',
        'Remote Scan':               'RemoteScan',
        'Remote Index Seek':         'RemoteIndexSeek',
        'Aggregate':                 'StreamAggregate',
        'Table Valued Function':     'TableScan',       // sprite's TableValuedFunction shows Σ — TableScan matches SSMS appearance
        'Table-valued function':     'TableScan',
        'Collapse':                  'Collapse',
        'Deleted Scan':              'DeletedScan',
        'Inserted Scan':             'InsertedScan',
        'Log Row Scan':              'LogRowScan',
        'Print':                     'Print',
        'Sequence':                  'Sequence',
        'Sequence Project':          'SequenceProject',
        'Segment':                   'Segment',
        'Row Count Spool':           'RowCountSpool',
        'Merge':                     'MergeInterval',
        'Update':                    'Update',
        'Delete':                    'Delete',
        'Insert':                    'Insert',
        'Statement':                 'Statement',
        'Parameter Table Scan':      'ConstantScan',
        'UDX':                       'UDX',
        'Split':                     'Split',
    };

    // ── V2 Icon set (individual PNGs from vscode-mssql) ──────────────────────
    // Set to true to use higher-quality individual PNG icons instead of sprite sheet.
    // Set to false to revert to legacy sprite-based icons (coloured).
    // Controlled at runtime via queryPlanInteropV2.setUseV2Icons(bool).
    let USE_V2_ICONS = false;

    // V2 map — same keys as ICON_MAP but values are qp-icon2-* suffixes
    // matching the CSS classes in qp_icons_v2.css.
    const ICON_MAP_V2 = {
        'Adaptive Join':             'AdaptiveJoin',
        'Clustered Index Scan':      'ClusteredIndexScan',
        'Clustered Index Seek':      'ClusteredIndexSeek',
        'Clustered Index Delete':    'ClusteredIndexDelete',
        'Clustered Index Insert':    'ClusteredIndexInsert',
        'Clustered Index Update':    'ClusteredIndexUpdate',
        'Clustered Index Merge':     'ClusteredIndexMerge',
        'Clustered Update':          'ClusteredUpdate',
        'Columnstore Index Scan':    'ColumnstoreIndexScan',
        'Columnstore Index Delete':  'ColumnstoreIndexDelete',
        'Columnstore Index Insert':  'ColumnstoreIndexInsert',
        'Columnstore Index Merge':   'ColumnstoreIndexMerge',
        'Columnstore Index Update':  'ColumnstoreIndexUpdate',
        'Index Scan':                'IndexScan',
        'Index Seek':                'IndexSeek',
        'Index Delete':              'IndexDelete',
        'Index Insert':              'IndexInsert',
        'Index Update':              'IndexUpdate',
        'Index Spool':               'IndexSpool',
        'Table Scan':                'TableScan',
        'Table Delete':              'TableDelete',
        'Table Insert':              'TableInsert',
        'Table Update':              'TableUpdate',
        'Table Merge':               'TableMerge',
        'Table Spool':               'TableSpool',
        'Key Lookup':                'KeyLookup',
        'RID Lookup':                'RIDLookup',
        'Bookmark Lookup':           'BookmarkLookup',
        'Hash Match':                'HashMatch',
        'Hash Aggregate':            'HashMatch',
        'Nested Loops':              'NestedLoops',
        'Merge Join':                'MergeJoin',
        'Sort':                      'Sort',
        'Stream Aggregate':          'StreamAggregate',
        'Compute Scalar':            'ComputeScalar',
        'Filter':                    'Filter',
        'Top':                       'Top',
        'Result':                    'Result',
        'Select':                    'Result',
        'Concatenation':             'Concatenation',
        'Parallelism':               'Parallelism',
        'Bitmap':                    'Bitmap',
        'Lazy Spool':                'Spool',
        'Eager Spool':               'Spool',
        'Assert':                    'Assert',
        'Constant Scan':             'ConstantScan',
        'Remote Query':              'RemoteQuery',
        'Remote Scan':               'RemoteScan',
        'Remote Index Scan':         'RemoteIndexScan',
        'Remote Index Seek':         'RemoteIndexSeek',
        'Remote Insert':             'RemoteInsert',
        'Remote Delete':             'RemoteDelete',
        'Remote Update':             'RemoteUpdate',
        'Aggregate':                 'Aggregate',
        'Table Valued Function':     'TableValuedFunction',
        'Table-valued function':     'TableValuedFunction',
        'Collapse':                  'Collapse',
        'Deleted Scan':              'DeletedScan',
        'Inserted Scan':             'InsertedScan',
        'Log Row Scan':              'LogRowScan',
        'Print':                     'Print',
        'Sequence':                  'Sequence',
        'Sequence Project':          'SequenceProject',
        'Segment':                   'Segment',
        'Row Count Spool':           'RowCountSpool',
        'Merge':                     'MergeInterval',
        'Update':                    'Update',
        'Delete':                    'Delete',
        'Insert':                    'Insert',
        'Statement':                 'SQL',
        'Parameter Table Scan':      'ParameterTableScan',
        'UDX':                       'UDX',
        'Split':                     'Split',
        'Window Aggregate':          'WindowAggregate',
        'Assign':                    'Assign',
        'Convert':                   'Convert',
        'Declare':                   'Declare',
        'If':                        'If',
        'Intrinsic':                 'Intrinsic',
        'Predict':                   'Predict',
        'Rank':                      'Rank',
        'Switch':                    'Switch',
        'Trim':                      'Trim',
        'Union':                     'Union',
        'Union All':                 'UnionAll',
        'Apply':                     'Apply',
        'Foreign Key References Check': 'ForeignKeyReferencesCheck',
    };

    function iconClass(type) {
        if (USE_V2_ICONS) {
            return 'qp-icon2-' + (ICON_MAP_V2[type] || 'IteratorCatchAll');
        }
        return 'qp-icon-' + (ICON_MAP[type] || 'Catchall');
    }

    // ── Cost → colour ─────────────────────────────────────────────────────────
    // Canonical status vars ONLY — body.colorblind-mode remaps them via
    // Accessibility.css. Never return literal status hex from here.
    function costColor(pct) {
        if (pct < 5)  return 'var(--green)';
        if (pct < 20) return 'var(--yellow)';
        if (pct < 40) return 'var(--orange)';
        return 'var(--red)';
    }

    // ── {OPTION} substitution for DISPLAY / COPY (F-B, ruled 2026-09-01) ──────
    //
    // WHAT WAS WRONG. This file used to substitute its own hardcoded literals here —
    // ONLINE→OFF, SORT_IN_TEMPDB→ON, MAXDOP→0, DATA_COMPRESSION→NONE, RESUMABLE and
    // OPTIMIZE_FOR_SEQUENTIAL_KEY dropped — while QueryPlanModal.ApplyIndexOptions substituted the
    // live checkbox state on execute. The C# defaults are ONLINE ON / SORT_IN_TEMPDB ON /
    // MAXDOP 8, so the preview disagreed with the executed statement on a freshly opened modal
    // with nothing touched. Always-on divergence, and the operator read the preview.
    //
    // THE FIX IS DELETION, NOT ALIGNMENT. Two implementations of one substitution drift; copying
    // the C# values into this file would have re-created the same defect with a longer fuse. The
    // substitution now happens in exactly one place — ApplyIndexOptions, the method execute calls —
    // and this file asks for its output. Byte-for-byte parity is structural, not maintained.
    //
    // THE COST. It is asynchronous, so a preview cannot be produced inside a synchronous render.
    // Every site below renders the TEMPLATE first (visibly a template — '{ONLINE}', not a wrong
    // literal), stores it on the element, and fills in the resolved text when .NET answers. If the
    // ref is missing the template is what stays on screen: unhelpful, but never a false statement
    // about what would run.

    const QP_TEMPLATE_ATTR = 'data-qp-ddl-template';

    // Resolves a {OPTION} template through the C# substitution. Returns the template unchanged
    // when there is no .NET ref — never a guessed literal.
    async function resolveOptions(ddl) {
        const text = ddl || '';
        if (!_dotNetRef) return text;
        try {
            return await _dotNetRef.invokeMethodAsync('PreviewIndexDdl', text);
        } catch (e) {
            console.warn('[queryPlanV2] index preview substitution failed; showing the template', e);
            return text;
        }
    }

    // Renders a resolved preview into an element and remembers the template on it, so
    // refreshOptionPreviews() can re-resolve every preview when an option checkbox changes.
    function renderOptionPreview(el, ddl) {
        const text = ddl || '';
        el.setAttribute(QP_TEMPLATE_ATTR, text);
        el.textContent = text;
        resolveOptions(text).then(resolved => { el.textContent = resolved; });
    }

    // ── Number formatting ─────────────────────────────────────────────────────
    function fmt(n) {
        if (n == null || n === '') return '–';
        n = +n;
        if (n >= 1e9) return (n / 1e9).toFixed(2) + 'B';
        if (n >= 1e6) return (n / 1e6).toFixed(2) + 'M';
        if (n >= 1e3) return (n / 1e3).toFixed(1) + 'K';
        return (n % 1 === 0 ? n.toFixed(0) : n.toFixed(4));
    }

    // ── Row estimate mismatch (edge colour and tooltip) ───────────────────────
    // actualRows is the total over ALL executions and estimateRows is PER execution, so the actual figure is compared
    // with estimateRows x estimateExecutions (missing executions = 1). The parser's "Row Estimate Mismatch" badge
    // applies the same rule (ExecutionPlanParser). Returns null when there is nothing to flag, else the estimate for
    // all executions, the ratio and 'over' or 'under' (beyond 10x either way).
    // Guard: Tests/SQLTriage.Tests/Scripts/markupEncoders.test.js (MarkupEncodersScriptTests).
    function rowEstimateMismatch(estimateRows, estimateExecutions, actualRows) {
        if (actualRows === null || actualRows === undefined) return null;
        const est = estimateRows || 0;
        if (!(est > 0)) return null;
        const estAll = est * (estimateExecutions ?? 1);
        const ratio = actualRows / estAll;
        if (ratio > 10) return { kind: 'over', estAll: estAll, ratio: ratio };
        if (ratio < 0.1) return { kind: 'under', estAll: estAll, ratio: ratio };
        return null;
    }

    // The colour and tooltip of the edge INTO targetNode (null when the edge has no target node): red when the actual
    // rows are over 10x the estimate for all executions, amber when under 0.1x, else neutral grey with no tooltip.
    // Guard: Tests/SQLTriage.Tests/Scripts/markupEncoders.test.js (MarkupEncodersScriptTests) cuts and runs this body.
    function edgeMismatchStyle(targetNode) {
        const estRows  = targetNode ? (targetNode.estimateRows || 0) : 0;
        const actRows  = targetNode ? (targetNode.actualRows   ?? null) : null;
        const mismatch = rowEstimateMismatch(estRows, targetNode ? targetNode.estimateExecutions : 1, actRows);
        if (mismatch && mismatch.kind === 'over') {
            return { color: 'var(--red)',
                     tip: `Estimate (all executions): ${fmt(mismatch.estAll)} → Actual: ${fmt(actRows)} (×${mismatch.ratio.toFixed(0)} over)` };
        }
        if (mismatch) {
            return { color: 'var(--orange)',
                     tip: `Estimate (all executions): ${fmt(mismatch.estAll)} → Actual: ${fmt(actRows)} (×${(1/mismatch.ratio).toFixed(0)} under)` };
        }
        return { color: '#5a5a5a', tip: null };   // neutral (not a status colour)
    }

    // ── Tree layout ───────────────────────────────────────────────────────────

    // INVARIANT (I4): no layout or tree walk here recurses once per plan-tree level, and none hangs on a cycle. Each
    // walk is a loop over an explicit stack that keeps the ids on the current path; meeting one again throws (the
    // render's catch shows it). A node reached by two parents (not a cycle) is walked twice, as before. Guard:
    // QueryPlanV2LayoutScriptTests (same positions as the frozen recursive version; a 5,000-level chain on a small stack).

    /**
     * Reingold–Tilford–style layout, post-order, as a loop.
     * Returns the subtree height (px) and fills positions[nodeId] = {x, y}.
     * x = depth * (NODE_W + H_GAP)  → grows right (root at x=0, leaves rightmost)
     * y is computed so each node is centred on its children.
     */
    function computeLayout(nodeId, childMap, positions, depth) {
        const onPath = new Set();
        const stack = [];
        let result = 0;
        function enter(id, d) {
            if (onPath.has(id)) throw new Error('plan graph has a cycle');
            onPath.add(id);
            stack.push({ id: id, depth: d, kids: childMap[id] || [], heights: [] });
        }
        enter(nodeId, depth);
        while (stack.length > 0) {
            const f = stack[stack.length - 1];
            // Layout each child subtree independently (each starts at y=0), in order, before any shift
            if (f.heights.length < f.kids.length) {
                enter(f.kids[f.heights.length], f.depth + 1);
                continue;
            }
            let height;
            if (f.kids.length === 0) {
                positions[f.id] = { x: f.depth * (NODE_W + H_GAP), y: 0 };
                height = NODE_H;
            } else {
                // Stack children vertically
                let yOff = 0;
                f.kids.forEach((cid, i) => {
                    shiftSubtree(cid, childMap, positions, 0, yOff);
                    yOff += f.heights[i];
                    if (i < f.kids.length - 1) yOff += V_GAP;
                });

                // Centre this node on the midpoint between first and last child centres
                const fy = positions[f.kids[0]].y + NODE_H / 2;
                const ly = positions[f.kids[f.kids.length - 1]].y + NODE_H / 2;
                const ny = (fy + ly) / 2 - NODE_H / 2;

                positions[f.id] = { x: f.depth * (NODE_W + H_GAP), y: ny };
                height = Math.max(NODE_H, yOff);
            }
            stack.pop();
            onPath.delete(f.id);
            if (stack.length > 0) stack[stack.length - 1].heights.push(height);
            else result = height;
        }
        return result;
    }

    /** Moves nodeId and every node under it by (dx, dy), pre-order, as a loop. */
    function shiftSubtree(nodeId, childMap, positions, dx, dy) {
        const p0 = positions[nodeId];
        if (p0) { p0.x += dx; p0.y += dy; }
        const onPath = new Set([nodeId]);
        const stack = [{ id: nodeId, kids: childMap[nodeId] || [], next: 0 }];
        while (stack.length > 0) {
            const f = stack[stack.length - 1];
            if (f.next >= f.kids.length) { stack.pop(); onPath.delete(f.id); continue; }
            const cid = f.kids[f.next++];
            if (onPath.has(cid)) throw new Error('plan graph has a cycle');
            onPath.add(cid);
            const p = positions[cid];
            if (p) { p.x += dx; p.y += dy; }
            stack.push({ id: cid, kids: childMap[cid] || [], next: 0 });
        }
    }

    /** Every descendant id of rootId (a node under two parents is listed twice), as a loop. The collapse toggle
     *  uses the result as a set; its order is not part of the contract. */
    function descendantsOf(rootId, childMap) {
        const result = [];
        const onPath = new Set([rootId]);
        const stack = [{ id: rootId, kids: childMap[rootId] || [], next: 0 }];
        while (stack.length > 0) {
            const f = stack[stack.length - 1];
            if (f.next >= f.kids.length) { stack.pop(); onPath.delete(f.id); continue; }
            const cid = f.kids[f.next++];
            if (onPath.has(cid)) throw new Error('plan graph has a cycle');
            onPath.add(cid);
            result.push(cid);
            stack.push({ id: cid, kids: childMap[cid] || [], next: 0 });
        }
        return result;
    }

    // ── Detail Pane ───────────────────────────────────────────────────────────

    function createPane(container) {
        let pane = document.getElementById('qp-sidebar');
        if (pane) {
            pane.style.display = 'block';
            pane.innerHTML = '<div style="padding: 24px; color: var(--text-muted); text-align: center; margin-top: 50%;">Click an operator to view its properties</div>';
            return pane;
        }

        pane = document.createElement('div');
        pane.className = 'qp-v2-pane';
        container.appendChild(pane);
        return pane;
    }

    function showPane(pane, node, nodeEl) {
        if (pane.id !== 'qp-sidebar') {
            cancelFade(pane);
        }
        populatePane(pane, node);

        if (pane.id === 'qp-sidebar') {
            pane.style.opacity = '1';
            pane.style.pointerEvents = 'all';
            return;
        }

        // Position pane near the hovered operator instead of fixed top-right
        if (nodeEl) {
            const containerRect = pane.parentElement.getBoundingClientRect();
            const nodeRect      = nodeEl.getBoundingClientRect();
            const scrollLeft    = pane.parentElement.scrollLeft || 0;
            const scrollTop     = pane.parentElement.scrollTop  || 0;

            let left = (nodeRect.right - containerRect.left + scrollLeft) + 12;
            let top  = (nodeRect.top   - containerRect.top  + scrollTop);

            if (left + 670 > pane.parentElement.scrollWidth)
                left = (nodeRect.left - containerRect.left + scrollLeft) - 670 - 12;

            if (top < 4) top = 4;

            pane.style.top   = top  + 'px';
            pane.style.left  = left + 'px';
            pane.style.right = 'auto';
        }

        pane.style.transition = 'opacity 0.12s ease';
        pane.style.opacity    = '1';
        pane.style.pointerEvents = 'all';
    }

    function startFade(pane) {
        // Remove any previous transitionend listener then begin 1.5 s fade
        pane._onFadeEnd && pane.removeEventListener('transitionend', pane._onFadeEnd);
        pane._onFadeEnd = function () {
            if (parseFloat(pane.style.opacity) < 0.01)
                pane.style.pointerEvents = 'none';
            pane.removeEventListener('transitionend', pane._onFadeEnd);
            pane._onFadeEnd = null;
        };
        pane.addEventListener('transitionend', pane._onFadeEnd);
        pane.style.transition = 'opacity 2.5s ease';
        pane.style.opacity    = '0';
    }

    function cancelFade(pane) {
        // Freeze at current computed opacity, then snap to fully visible
        const live = parseFloat(window.getComputedStyle(pane).opacity);
        pane._onFadeEnd && pane.removeEventListener('transitionend', pane._onFadeEnd);
        pane._onFadeEnd = null;
        pane.style.transition = 'none';
        pane.style.opacity    = String(isNaN(live) ? 1 : live);
        // Force reflow so the transition:none takes effect before we change opacity
        pane.getBoundingClientRect();
        pane.style.transition = 'opacity 0.12s ease';
        pane.style.opacity    = '1';
        pane.style.pointerEvents = 'all';
    }

    function populatePane(pane, node) {
        const displayPct = node._individualPct ?? node.relativeCost;
        const cc         = costColor(displayPct);

        pane.innerHTML = '';

        // ── Header ────────────────────────────────────────────────────────────
        const hdr = document.createElement('div');
        hdr.className = 'qp-v2-pane-hdr';
        hdr.style.borderLeft = '4px solid ' + cc;

        const titleEl = document.createElement('span');
        titleEl.className   = 'qp-v2-pane-title';
        titleEl.textContent = node.physicalType || node.type;

        const copyBtn = document.createElement('button');
        copyBtn.className = 'qp-v2-copy-btn';
        copyBtn.title     = 'Copy to clipboard';
        copyBtn.innerHTML = '<i class="fa-solid fa-copy"></i>';

        hdr.append(titleEl, copyBtn);
        pane.appendChild(hdr);

        // ── Table (4-column grid: short props paired 2-per-row; wide rows span all) ──
        const rows = buildRows(node, displayPct);
        const tbl  = document.createElement('table');
        tbl.className = 'qp-v2-pane-table';

        // Wide rows get their own full-width row; short rows are paired left/right
        const WIDE_CLASSES = new Set(['pane-row-predicate', 'pane-row-index']);
        const WIDE_LABELS  = new Set(['Object', 'Warnings', 'Warning Details', 'Suggested Index',
                                      'Predicate', 'Seek Predicate', 'Output', 'Defined Values',
                                      'Outer References', 'Order By', 'Group By',
                                      'Partition Columns', 'Hash Keys (Probe)', 'Hash Keys (Build)']);

        const filteredRows = rows.filter(([, v]) => v != null && v !== '');
        let i = 0;
        while (i < filteredRows.length) {
            const [label, value, cls] = filteredRows[i];
            const isWide = cls && WIDE_CLASSES.has(cls) || WIDE_LABELS.has(label);

            if (isWide) {
                // Full-width row spanning all 4 columns
                const tr = document.createElement('tr');
                if (cls) tr.className = cls + ' pane-row-wide';
                else tr.className = 'pane-row-wide';
                const th = document.createElement('th');
                th.textContent = label;
                const td = document.createElement('td');
                td.colSpan = 3;
                if (cls === 'pane-row-index') {
                    // value is a SPEC (names only). C# builds the text: the advice is plain text, the
                    // statement is an {OPTION} template rendered through the shared substitution.
                    const advice = document.createElement('p');
                    advice.className = 'qp-v2-index-advice';
                    const pre = document.createElement('pre');
                    td.append(advice, pre);
                    previewSuggestedIndex(value).then(p => {
                        advice.textContent = p.advice;
                        if (p.template) renderOptionPreview(pre, p.template);
                        else pre.remove();
                    });
                } else {
                    td.textContent = value;
                }
                tr.append(th, td);
                tbl.appendChild(tr);
                i++;
            } else {
                // Pair two short rows into one 4-column table row
                const tr = document.createElement('tr');
                const th1 = document.createElement('th'); th1.textContent = label;
                const td1 = document.createElement('td'); td1.textContent = value;
                tr.append(th1, td1);

                const next = filteredRows[i + 1];
                const nextIsWide = next && (
                    (next[2] && WIDE_CLASSES.has(next[2])) || WIDE_LABELS.has(next[0])
                );
                if (next && !nextIsWide) {
                    const th2 = document.createElement('th'); th2.textContent = next[0];
                    const td2 = document.createElement('td'); td2.textContent = next[1];
                    tr.append(th2, td2);
                    i += 2;
                } else {
                    // Last odd row — span remaining columns
                    td1.colSpan = 3;
                    i++;
                }
                tbl.appendChild(tr);
            }
        }
        pane.appendChild(tbl);

        // ── Copy action ───────────────────────────────────────────────────────
        copyBtn.addEventListener('click', async () => {
            const kept = rows.filter(([, v]) => v != null && v !== '');
            const lines = [];
            for (const [k, v] of kept) {
                lines.push(k.padEnd(22) + (k === 'Suggested Index' ? await suggestedIndexCopyText(v) : v));
            }
            const text = (node.physicalType || node.type) + '\n' + lines.join('\n');
            copyToClipboard(text);
            copyBtn.innerHTML = '<i class="fa-solid fa-check"></i>';
            setTimeout(() => { copyBtn.innerHTML = '<i class="fa-solid fa-copy"></i>'; }, 1800);
        });

        // ── Index action bar: shown whenever a suggested index exists ────────
        const suggestedRow = rows.find(([label]) => label === 'Suggested Index');
        if (suggestedRow) {
            const spec = suggestedRow[1];
            const execBar = document.createElement('div');
            execBar.style.cssText = 'padding:8px 10px 6px;border-top:1px solid rgba(239,68,68,0.3);display:flex;align-items:center;gap:8px;flex-wrap:wrap;';

            // Copy DDL: the guardrail header, then the statement with the current options substituted.
            const copyDdlBtn = document.createElement('button');
            copyDdlBtn.className   = 'qp-exec-btn';
            copyDdlBtn.style.cssText = 'background:rgba(99,102,241,0.15);border-color:rgba(99,102,241,0.4);';
            copyDdlBtn.textContent = 'Copy DDL';
            copyDdlBtn.title       = 'Copy the index statement, with its guardrail header';
            copyDdlBtn.addEventListener('click', async () => {
                copyToClipboard(await suggestedIndexCopyText(spec));
                copyDdlBtn.textContent = 'Copied ✓';
                setTimeout(() => { copyDdlBtn.textContent = 'Copy DDL'; }, 1800);
            });
            execBar.appendChild(copyDdlBtn);

            // Execute on server: offered only when C# said it can work (No-Pants on, run_scripts held,
            // a live connection) AND a statement was built. C# re-checks all of it, asks the operator
            // to confirm, and returns the REAL outcome; "Index created" is shown for "created" only.
            if (_dotNetRef && _indexExecutionAvailable) {
                previewSuggestedIndex(spec).then(p => {
                    if (!p.template) return;
                    const execBtn = document.createElement('button');
                    execBtn.className   = 'qp-exec-btn';
                    execBtn.textContent = 'Execute on server';
                    execBtn.title       = 'No-Pants: asks you to confirm, then runs the index statement on the connected server';

                    const statusEl = document.createElement('span');
                    statusEl.style.cssText = 'font-size:11px;opacity:0.75;display:none;';

                    execBar.append(execBtn, statusEl);

                    execBtn.addEventListener('click', async () => {
                        execBtn.disabled    = true;
                        execBtn.textContent = 'Running…';
                        statusEl.style.display = 'inline';
                        statusEl.textContent   = '';
                        try {
                            const outcome = String(await _dotNetRef.invokeMethodAsync('ExecuteIndexFromOperator', spec) || '');
                            if (outcome === 'created') {
                                execBtn.textContent  = 'Done ✓';
                                statusEl.textContent = 'Index created';
                            } else {
                                execBtn.textContent  = 'Execute on server';
                                execBtn.disabled     = false;
                                statusEl.textContent = outcome === 'declined'
                                    ? 'Not run: no confirmation was received'
                                    : 'Not created: ' + (outcome || 'no outcome was returned');
                            }
                        } catch (e) {
                            execBtn.textContent  = 'Failed';
                            execBtn.disabled     = false;
                            statusEl.textContent = e.message || 'error';
                        }
                    });
                });
            }

            pane.appendChild(execBar);
        }
    }

    // Asks C# for a suggested index's advice, comment header and {OPTION} template (I-0: the one
    // builder is IndexDdl, through QueryPlanModal.PreviewSuggestedIndex). Without a .NET ref there is
    // no builder, so no statement is shown: advice text only, never a JS-built guess.
    async function previewSuggestedIndex(spec) {
        const none = advice => ({ advice: advice, header: '', template: '' });
        if (!spec) return none('');
        if (!_dotNetRef) return none('No index statement is shown here: the plan viewer could not reach SQLTriage to build one.');
        try {
            const p = await _dotNetRef.invokeMethodAsync('PreviewSuggestedIndex', spec);
            return { advice: (p && p.advice) || '', header: (p && p.header) || '', template: (p && p.template) || '' };
        } catch (e) {
            console.warn('[queryPlanV2] suggested-index preview failed', e);
            return none('No index statement is shown here: building it failed.');
        }
    }

    // What a copy button puts on the clipboard: the guardrail header, then the statement with the
    // current options substituted (critic C2: the header never passes through the substitution,
    // which deletes every '--' line). The advice alone when no statement was built.
    async function suggestedIndexCopyText(spec) {
        const p = await previewSuggestedIndex(spec);
        if (!p.template) return p.advice;
        return p.header + '\n' + await resolveOptions(p.template);
    }

    /**
     * Builds the SPEC of a suggested nonclustered index from a node's Predicate,
     * Seek Predicate, and Output fields: { database, schema, table, keyColumns,
     * includeColumns }, every name RAW (unquoted). A name holding a character outside
     * [\w\s#$@] may be mis-extracted: cut short to a different column, or read with
     * its brackets still on (see the spec comment below). It builds NO SQL text (I-0, lane
     * index-ddl-guardrails 2026-10-07): the statement, its guardrail header and its
     * advice come from C# (QueryPlanModal.PreviewSuggestedIndex -> IndexDdl), and
     * execution sends this spec, never a string. No database or schema in the plan
     * means C# refuses with a sentence; the old '[dbo]' guess is gone. A JS string
     * literal that reads as index DDL fails IndexDdlEmissionCensusTests (a tripwire).
     *
     * Algorithm:
     *  1. Extract all bracketed column chains ([a].[b].[c].[col]) from Predicate
     *     and Seek Predicate; take the last bracket segment as the column name.
     *  2. If the word "Scalar" appears before a column in the text, mark it scalar
     *     (scalars sort first — they are equality predicates).
     *  3. Deduplicate across Predicate + Seek Predicate.
     *  4. Extract Output columns (handles bare "table.col" and "[table].[col]").
     *  5. Remove from Output any column already in the key list.
     *  6. If no INCLUDE columns remain, omit INCLUDE().
     */
    function buildSuggestedIndex(node) {
        const table    = node.properties && node.properties['Table'];
        if (!table) return null;

        const pred     = node.predicate || '';
        const seekPred = (node.properties && node.properties['Seek Predicate']) || '';
        const output   = (node.properties && node.properties['Output'])         || '';

        // ── Extract bracketed column references from a predicate string ───────
        // Matches chains like [msdb].[dbo].[backupset].[colName]
        // Takes the LAST [segment] as the column name.
        // Marks a column "scalar" if "Scalar" appears in the text immediately before it
        // (not after AND/OR which begins a new predicate clause).
        function extractKeyCols(text) {
            const results  = [];
            const seen     = new Set();
            const chainRe  = /(\[[\w\s#$@]+\](?:\.\[[\w\s#$@]+\])+)/g;
            let   lastPos  = 0;
            let   m;
            while ((m = chainRe.exec(text)) !== null) {
                const chain  = m[1];
                const before = text.slice(lastPos, m.index);
                // "scalar" between the previous match end and this match start,
                // but not as part of "AND"/"OR" that resets context
                const clauseBefore = before.split(/\bAND\b|\bOR\b/i).pop() || '';
                const isScalar = /scalar/i.test(clauseBefore);
                lastPos = chainRe.lastIndex;

                const parts = chain.match(/\[[\w\s#$@]+\]/g);
                if (!parts || parts.length < 1) continue;
                const colBracketed = parts[parts.length - 1];          // e.g. [is_copy_only]
                const colKey       = colBracketed.toLowerCase();

                if (!seen.has(colKey)) {
                    seen.add(colKey);
                    results.push({ col: colBracketed, scalar: isScalar });
                } else if (isScalar) {
                    // Upgrade existing entry to scalar
                    const existing = results.find(r => r.col.toLowerCase() === colKey);
                    if (existing) existing.scalar = true;
                }
            }
            return results;
        }

        // ── Extract column names from Output (bare or bracketed) ─────────────
        // Output looks like: "backupset.col1, backupset.col2" or "[tbl].[col]"
        function extractOutputCols(text) {
            const cols = [];
            const seen = new Set();
            // First try bracketed chains
            const chainRe = /(\[[\w\s#$@]+\](?:\.\[[\w\s#$@]+\])+)/g;
            let m;
            while ((m = chainRe.exec(text)) !== null) {
                const parts = m[1].match(/\[[\w\s#$@]+\]/g);
                if (!parts) continue;
                const col = parts[parts.length - 1].replace(/^\[|\]$/g, ''); // strip brackets
                const key = col.toLowerCase();
                if (!seen.has(key)) { seen.add(key); cols.push(col); }
            }
            // Also handle bare "table.col" tokens not covered by bracketed regex
            text.split(/[\s,]+/).forEach(token => {
                token = token.trim();
                if (!token || token.startsWith('[')) return;
                const parts = token.split('.');
                const col   = parts[parts.length - 1].trim();
                const key   = col.toLowerCase();
                if (col && !seen.has(key)) { seen.add(key); cols.push(col); }
            });
            return cols;
        }

        // ── Merge predicate + seek predicate columns ──────────────────────────
        const predCols     = extractKeyCols(pred);
        const seekPredCols = extractKeyCols(seekPred);
        const keyMap       = new Map();   // normalised-key → { col, scalar }

        [...predCols, ...seekPredCols].forEach(({ col, scalar }) => {
            const k = col.toLowerCase();
            if (!keyMap.has(k)) keyMap.set(k, { col, scalar });
            else if (scalar)    keyMap.get(k).scalar = true;
        });

        if (keyMap.size === 0) return null;

        // Scalars first, then normal
        const allKeyEntries = [...keyMap.values()];
        const keyColsFinal  = [
            ...allKeyEntries.filter(x =>  x.scalar).map(x => x.col),
            ...allKeyEntries.filter(x => !x.scalar).map(x => x.col),
        ];

        // ── Build INCLUDE (output columns not already in keys) ────────────────
        const keyKeys     = new Set([...keyMap.keys()]);
        const outputCols  = extractOutputCols(output);
        const includeCols = outputCols.filter(c => !keyKeys.has(c.toLowerCase()) &&
                                                   !keyKeys.has('[' + c.toLowerCase() + ']'));

        // ── Spec (raw names; C# quotes every one) ─────────────────────────────
        // The column regexes read only names made of [\w\s#$@] (\w is ASCII here). A name holding
        // any other character may be mis-extracted: a predicate on [a]]b] yields the key column 'a',
        // a different column, and an Output column read after a schema holding a space can come
        // back still bracketed. C# quotes whatever arrives, so a mis-extracted name gives a
        // statement on the wrong column or a missing one. Not fixed here (wrong-column case carried
        // to lane gemini-planviewer, index-ddl-guardrails fix round 1, VF-5).
        const raw = c => (c.startsWith('[') && c.endsWith(']')) ? c.slice(1, -1) : c;
        return {
            database:       node.objectDb || null,
            schema:         node.objectSchema || null,
            table:          table,
            keyColumns:     keyColsFinal.map(raw),
            includeColumns: includeCols.slice(),
        };
    }

    /**
     * Returns [ [label, value, optionalRowClass], ... ]
     * Rows with a null/empty value are filtered out by populatePane.
     */
    function buildRows(node, displayPct) {
        const rows = [];

        rows.push(['Node ID',         String(node.id)]);

        // Show logical op only when it differs from physical
        if (node.type && node.physicalType && node.type !== node.physicalType)
            rows.push(['Logical Op', node.type]);

        // Full object path: [db].[schema].[table].[index]
        if (node.subtext && node.subtext.length > 0) {
            const parts = [];
            if (node.objectDb)     parts.push('[' + node.objectDb     + ']');
            if (node.objectSchema) parts.push('[' + node.objectSchema + ']');
            node.subtext.forEach(s => parts.push('[' + s + ']'));
            rows.push(['Object', parts.join('.')]);
        }

        rows.push(['Est. Rows',       fmt(node.estimateRows)]);
        if (node.actualRows != null)
            rows.push(['Actual Rows', fmt(node.actualRows)]);
        rows.push(['Est. Executions', fmt(node.estimateExecutions ?? 1)]);
        rows.push(['Avg Row Size',    node.avgRowSize + ' B']);

        rows.push(['CPU Cost',        (+node.estimateCPU).toFixed(6)]);
        rows.push(['I/O Cost',        (+node.estimateIO ).toFixed(6)]);
        rows.push(['Operator Cost',   (+node.cost).toFixed(6) + ' (' + displayPct.toFixed(1) + '%)']);
        rows.push(['Subtree Cost',    (+node.subTreeCost).toFixed(6)]);

        if (node.isParallel)
            rows.push(['Exec. Mode', 'Parallel']);

        // ── Dynamic properties from the parser ──────────────────────────────────
        const propOrder = [
            'Actual Executions', 'Actual Elapsed (ms)', 'Actual CPU (ms)',
            'Actual Rows Read', 'Actual Scans',
            'Actual Logical Reads', 'Actual Physical Reads', 'Actual Read-Ahead',
            'Thread Count',
            'Est. Rows Read', 'Table Cardinality', 'Estimated Rebinds', 'Estimated Rewinds',
            'Ordered', 'Scan Ordered', 'Scan Direction', 'Storage',
            'Table', 'Index', 'Lookup', 'Forced Index', 'Force Scan', 'NOEXPAND Hint',
            'Seek Predicate', 'Output', 'Defined Values',
            'Hash Keys (Probe)', 'Hash Keys (Build)', 'Probe Column',
            'Order By', 'Group By', 'Partition Columns', 'Outer References',
            'Warning Details'
        ];
        if (node.properties) {
            const shown = new Set();
            propOrder.forEach(key => {
                if (node.properties[key] != null) {
                    const cls = (key === 'Seek Predicate' || key === 'Output' ||
                                 key === 'Defined Values' || key === 'Warning Details' ||
                                 key === 'Outer References')
                        ? 'pane-row-predicate' : undefined;
                    rows.push([key, node.properties[key], cls]);
                    shown.add(key);
                }
            });
            Object.keys(node.properties).forEach(key => {
                if (!shown.has(key))
                    rows.push([key, node.properties[key]]);
            });
        }

        if (node.predicate)
            rows.push(['Predicate', node.predicate, 'pane-row-predicate']);

        const suggestedIdx = buildSuggestedIndex(node);
        if (suggestedIdx)
            rows.push(['Suggested Index', suggestedIdx, 'pane-row-index']);

        if (node.badges && node.badges.length > 0)
            rows.push(['Warnings', node.badges.join(', ')]);

        return rows;
    }

    // ── Statement banner (lane hint-override, stage 1, A2) ───────────────────
    // ONE statement-level banner under the statement header. Signals that describe the whole statement
    // (a plan guide, a Query Store hint, a row goal) go here; later statement-level signals join the same
    // element rather than adding another. Plan-guide names and hint text are server data: every string is
    // set with textContent or title, never innerHTML (tripwire: ExecutionPlanStatementSignalsTests).
    function renderStatementBanner(container, sig) {
        if (!sig) return;
        const items = [];
        if (sig.planGuideName) {
            items.push({
                cls: 'qp-v2-sig-guide',
                text: 'Plan guide: ' + sig.planGuideName + (sig.planGuideDb ? ' (in ' + sig.planGuideDb + ')' : ''),
                title: 'A plan guide changed how SQL Server compiled this statement.'
            });
        }
        if (sig.queryStoreHintId) {
            items.push({
                cls: 'qp-v2-sig-qshint',
                text: 'Query Store hint: ' + (sig.queryStoreHintText || ('id ' + sig.queryStoreHintId)),
                title: 'A Query Store hint replaced this statement\'s OPTION clause.' +
                       (sig.queryStoreHintSource ? ' Source: ' + sig.queryStoreHintSource + '.' : '')
            });
        }
        if (sig.rowGoal === 'Applied') {
            items.push({
                cls: 'qp-v2-sig-rowgoal',
                text: 'Row goal on this plan',
                title: 'The optimizer planned to return the first rows early. Row goals come from TOP, EXISTS, IN and FAST n.'
            });
        } else if (sig.rowGoal === 'Unknown') {
            items.push({
                cls: 'qp-v2-sig-unknown',
                text: 'Row goal: unknown on this build',
                title: 'This plan\'s SQL Server build is not one where SQLTriage has confirmed the row-goal attribute appears, ' +
                       'so its absence proves nothing.' + (sig.build ? ' Build ' + sig.build + '.' : '')
            });
        }
        (sig.warnings || []).forEach(function (w) { items.push({ cls: 'qp-v2-sig-warning', text: 'Statement warning: ' + w, title: 'SQL Server attached this warning to the whole statement, not to one operator.' }); });
        if (items.length === 0) return;

        const bar = document.createElement('div');
        bar.className = 'qp-v2-stmt-banner';
        bar.setAttribute('role', 'note');
        items.forEach(function (it) {
            const b = document.createElement('span');
            b.className = 'qp-v2-stmt-badge ' + it.cls;
            b.textContent = it.text;
            b.title = it.title;
            bar.appendChild(b);
        });
        container.appendChild(bar);
    }

    // ── Main render ───────────────────────────────────────────────────────────

    function render(container, graph) {
        if (!graph.nodes || graph.nodes.length === 0) {
            container.innerHTML =
                '<p style="color:#888;padding:24px;font-size:12px;font-family:Consolas,monospace;">' +
                'No execution plan operators found. The plan XML may be empty or in an unsupported format.</p>';
            return;
        }

        // Container must be position:relative so the pane can be absolute
        container.style.position = 'relative';

        // ── Statement header ──────────────────────────────────────────────────
        if (graph.query) {
            const hdr = document.createElement('div');
            hdr.className = 'qp-v2-stmt-hdr';

            const lbl = document.createElement('span');
            lbl.className   = 'qp-v2-stmt-label';
            lbl.textContent = 'SQL';

            const sql = document.createElement('span');
            sql.className   = 'qp-v2-stmt-sql';
            sql.textContent = graph.query.replace(/\s+/g, ' ').trim();

            hdr.append(lbl, sql);
            container.appendChild(hdr);
        }

        // ── Statement banner: plan guide, Query Store hint, row goal (one element) ──
        renderStatementBanner(container, graph.statementSignals);

        // Build lookup structures
        const nodeMap  = {};
        const childMap = {};

        graph.nodes.forEach(n => {
            nodeMap[n.id]  = n;
            childMap[n.id] = [];
        });
        graph.edges.forEach(e => {
            if (childMap[e.source] !== undefined) childMap[e.source].push(e.target);
        });

        // Compute individual node cost = own subtree% minus sum of direct children subtree%
        // (matches SSMS "Cost: N %" — each operator's own contribution, not cumulative)
        graph.nodes.forEach(n => {
            const childSum = (childMap[n.id] || [])
                .reduce((sum, cid) => sum + (nodeMap[cid] ? (nodeMap[cid].relativeCost || 0) : 0), 0);
            n._individualPct = Math.max(0, (n.relativeCost || 0) - childSum);
        });

        // Find root (no incoming edges)
        const hasParent = new Set(graph.edges.map(e => e.target));
        const roots     = graph.nodes.filter(n => !hasParent.has(n.id));
        if (roots.length === 0) return;
        const rootId = roots[0].id;

        // Compute layout
        const positions = {};
        computeLayout(rootId, childMap, positions, 0);

        // Normalise to (0,0)
        const allPos = Object.values(positions);
        const minX   = Math.min(...allPos.map(p => p.x));
        const minY   = Math.min(...allPos.map(p => p.y));
        allPos.forEach(p => { p.x -= minX; p.y -= minY; });

        const canvasW = Math.max(...allPos.map(p => p.x)) + NODE_W + PAD * 2;
        const canvasH = Math.max(...allPos.map(p => p.y)) + NODE_H + PAD * 2;

        // ── Plan Summary panel ───────────────────────────────────────────────
        if (graph.summary) {
            const s = graph.summary;
            const panel = document.createElement('div');
            panel.className = 'qp-v2-summary';

            // Header (collapsible)
            const header = document.createElement('div');
            header.className = 'qp-v2-summary-header';
            header.innerHTML = '<i class="fa-solid fa-chart-bar"></i> Plan Summary';
            const toggle = document.createElement('span');
            toggle.className = 'qp-v2-summary-toggle';
            toggle.textContent = '▼';
            header.appendChild(toggle);
            panel.appendChild(header);

            const body = document.createElement('div');
            body.className = 'qp-v2-summary-body';

            header.addEventListener('click', function () {
                body.classList.toggle('collapsed');
                toggle.textContent = body.classList.contains('collapsed') ? '▶' : '▼';
            });

            // ── Summary warnings (top, highlighted) ─────────────────────────────
            if (s.warnings && s.warnings.length > 0) {
                const warnBox = document.createElement('div');
                warnBox.className = 'qp-v2-summary-warnings';
                s.warnings.forEach(function (w) {
                    const item = document.createElement('div');
                    item.className = 'qp-v2-summary-warn-item';
                    item.innerHTML = '<i class="fa-solid fa-triangle-exclamation"></i> ' + escHtml(w);
                    warnBox.appendChild(item);
                });
                body.appendChild(warnBox);
            }

            // ── Metrics grid ────────────────────────────────────────────────────
            const grid = document.createElement('div');
            grid.className = 'qp-v2-summary-grid';

            function addMetric(label, value, cls) {
                if (value == null || value === '') return;
                const cell = document.createElement('div');
                cell.className = 'qp-v2-summary-metric' + (cls ? ' ' + cls : '');
                cell.innerHTML = '<span class="qp-v2-sm-label">' + escHtml(label) + '</span>' +
                                 '<span class="qp-v2-sm-value">' + escHtml(String(value)) + '</span>';
                grid.appendChild(cell);
            }

            addMetric('CE Version', s.ceVersion);
            addMetric('Optimization', s.optimizationLevel);
            if (s.earlyAbortReason) addMetric('Abort Reason', s.earlyAbortReason, 'warn');
            addMetric('DOP', s.dop);
            if (s.nonParallelReason) addMetric('Serial Reason', s.nonParallelReason);
            if (s.compileTimeMs != null) addMetric('Compile Time', s.compileTimeMs + ' ms');
            if (s.compileCpuMs != null) addMetric('Compile CPU', s.compileCpuMs + ' ms');
            if (s.compileMemoryKB != null) addMetric('Compile Memory', Math.round(s.compileMemoryKB) + ' KB');
            if (s.memoryGrantKB != null) addMetric('Memory Grant', Math.round(s.memoryGrantKB).toLocaleString() + ' KB');
            if (s.cachedPlanSizeKB != null) addMetric('Cached Plan', Math.round(s.cachedPlanSizeKB) + ' KB');
            addMetric('Parameterization', s.parameterization);
            if (s.queryHash) addMetric('Query Hash', s.queryHash);
            if (s.planHash) addMetric('Plan Hash', s.planHash);

            if (grid.children.length > 0) body.appendChild(grid);

            // Helper: create a collapsible summary section with chevron toggle
            function makeSec(iconClass, label) {
                const sec = document.createElement('div');
                sec.className = 'qp-v2-summary-section';

                const titleEl = document.createElement('div');
                titleEl.className = 'qp-v2-summary-sec-title';
                titleEl.innerHTML = '<span><i class="' + iconClass + '"></i> ' + escHtml(label) + '</span>';

                const chevron = document.createElement('span');
                chevron.className   = 'qp-v2-sec-chevron';
                chevron.textContent = '▼';
                titleEl.appendChild(chevron);

                const secBody = document.createElement('div');
                secBody.className = 'qp-v2-sec-body';

                titleEl.addEventListener('click', function () {
                    sec.classList.toggle('collapsed');
                    chevron.textContent = sec.classList.contains('collapsed') ? '▶' : '▼';
                });

                sec.append(titleEl, secBody);
                return { sec, body: secBody };
            }

            // ── Parameters table ────────────────────────────────────────────────
            if (s.parameters && s.parameters.length > 0) {
                const { sec, body: sb } = makeSec('fa-solid fa-at', 'Parameters');
                const tbl = document.createElement('table');
                tbl.className = 'qp-v2-summary-table';
                tbl.innerHTML = '<tr><th>Name</th><th>Type</th><th>Compiled</th><th>Runtime</th></tr>';
                s.parameters.forEach(function (p) {
                    const mismatch = p.compiledValue && p.runtimeValue && p.compiledValue !== p.runtimeValue;
                    const tr = document.createElement('tr');
                    if (mismatch) tr.className = 'qp-v2-param-mismatch';
                    tr.innerHTML = '<td>' + escHtml(p.name) + '</td>' +
                                   '<td>' + escHtml(p.dataType || '') + '</td>' +
                                   '<td>' + escHtml(p.compiledValue || '-') + '</td>' +
                                   '<td>' + escHtml(p.runtimeValue || '-') + '</td>';
                    tbl.appendChild(tr);
                });
                sb.appendChild(tbl);
                body.appendChild(sec);
            }

            // ── Wait stats ──────────────────────────────────────────────────────
            if (s.waitStats && s.waitStats.length > 0) {
                const { sec, body: sb } = makeSec('fa-solid fa-hourglass-half', 'Wait Stats');
                const tbl = document.createElement('table');
                tbl.className = 'qp-v2-summary-table';
                tbl.innerHTML = '<tr><th>Wait Type</th><th>Time (ms)</th><th>Count</th></tr>';
                s.waitStats.forEach(function (w) {
                    const tr = document.createElement('tr');
                    tr.innerHTML = '<td>' + escHtml(w.waitType) + '</td>' +
                                   '<td>' + w.waitMs.toFixed(1) + '</td>' +
                                   '<td>' + w.waitCount + '</td>';
                    tbl.appendChild(tr);
                });
                sb.appendChild(tbl);
                body.appendChild(sec);
            }

            // ── Statistics used ─────────────────────────────────────────────────
            if (s.statsUsed && s.statsUsed.length > 0) {
                const { sec, body: sb } = makeSec('fa-solid fa-chart-simple', 'Statistics Used (' + s.statsUsed.length + ')');
                const tbl = document.createElement('table');
                tbl.className = 'qp-v2-summary-table';
                tbl.innerHTML = '<tr><th>Statistic</th><th>Table</th><th>Modifications</th><th>Sampling %</th><th>Last Update</th></tr>';
                s.statsUsed.forEach(function (st) {
                    const stale = st.modCount && st.modCount > 1000;
                    const tr = document.createElement('tr');
                    if (stale) tr.className = 'qp-v2-stat-stale';
                    tr.innerHTML = '<td>' + escHtml(st.name) + '</td>' +
                                   '<td>' + escHtml(st.table || '') + '</td>' +
                                   '<td>' + (st.modCount != null ? st.modCount.toLocaleString() : '-') + '</td>' +
                                   '<td>' + (st.samplingPct != null ? st.samplingPct.toFixed(1) + '%' : '-') + '</td>' +
                                   '<td>' + escHtml(st.lastUpdate || '-') + '</td>';
                    tbl.appendChild(tr);
                });
                sb.appendChild(tbl);
                body.appendChild(sec);
            }

            // ── SET options ─────────────────────────────────────────────────────
            if (s.setOptions) {
                const keys = Object.keys(s.setOptions);
                if (keys.length > 0) {
                    const { sec, body: sb } = makeSec('fa-solid fa-sliders', 'SET Options');
                    const chips = document.createElement('div');
                    chips.className = 'qp-v2-set-options';
                    keys.forEach(function (k) {
                        const chip = document.createElement('span');
                        chip.className = 'qp-v2-set-chip ' + (s.setOptions[k] ? 'on' : 'off');
                        chip.textContent = k + ': ' + (s.setOptions[k] ? 'ON' : 'OFF');
                        chips.appendChild(chip);
                    });
                    sb.appendChild(chips);
                    body.appendChild(sec);
                }
            }

            // ── Trace flags ─────────────────────────────────────────────────────
            if (s.traceFlags && s.traceFlags.length > 0) {
                const { sec, body: sb } = makeSec('fa-solid fa-flag', 'Trace Flags');
                const chips = document.createElement('div');
                chips.className = 'qp-v2-set-options';
                s.traceFlags.forEach(function (tf) {
                    const chip = document.createElement('span');
                    chip.className = 'qp-v2-set-chip on';
                    chip.textContent = tf;
                    chips.appendChild(chip);
                });
                sb.appendChild(chips);
                body.appendChild(sec);
            }

            panel.appendChild(body);
            container.appendChild(panel);
        }

        // ── Recommendations banner ────────────────────────────────────────────
        if (graph.recommendations && graph.recommendations.length > 0) {
            const banner = document.createElement('div');
            banner.className = 'qp-v2-banner';
            // Only a "ddl" entry is an {OPTION} template. The summary and the guardrail advice are
            // plain text: through renderOptionPreview they would gain a ';' and lose any '--' line
            // (critic C2). recommendationKinds is parallel to recommendations (ExecutionPlanParser).
            const kinds = graph.recommendationKinds || [];
            graph.recommendations.forEach((rec, i) => {
                if (i > 0) banner.appendChild(document.createElement('hr'));
                const pre = document.createElement('pre');
                pre.className = 'qp-v2-banner-rec';
                if (kinds[i] === 'ddl') renderOptionPreview(pre, rec);
                else pre.textContent = rec;
                banner.appendChild(pre);
            });
            container.appendChild(banner);
        }

        // ── Zoom/pan viewport ─────────────────────────────────────────────────
        const viewport = document.createElement('div');
        viewport.className = 'qp-v2-viewport';
        container.appendChild(viewport);

        // Toolbar overlay (zoom controls)
        const toolbar = document.createElement('div');
        toolbar.className = 'qp-v2-toolbar';
        toolbar.innerHTML =
            '<button class="qp-v2-tb-btn" data-action="zoomin"  title="Zoom in">+</button>' +
            '<button class="qp-v2-tb-btn" data-action="zoomout" title="Zoom out">−</button>' +
            '<button class="qp-v2-tb-btn" data-action="fit"     title="Fit / reset">⤢</button>';
        viewport.appendChild(toolbar);

        // ── Canvas wrapper ────────────────────────────────────────────────────
        const wrap = document.createElement('div');
        wrap.style.cssText = `position:relative;width:${canvasW}px;height:${canvasH}px;transform-origin:0 0;`;
        viewport.appendChild(wrap);

        // ── SVG edge layer (behind nodes) ─────────────────────────────────────
        const SVG_NS = 'http://www.w3.org/2000/svg';
        const svg    = document.createElementNS(SVG_NS, 'svg');
        svg.setAttribute('width',  canvasW);
        svg.setAttribute('height', canvasH);
        svg.style.cssText = 'position:absolute;top:0;left:0;overflow:visible;';
        wrap.appendChild(svg);

        // ── Edge hover tooltip (shared, one per render) ───────────────────────
        const edgeTip = document.createElement('div');
        edgeTip.className = 'qp-edge-tooltip';
        edgeTip.style.display = 'none';
        container.appendChild(edgeTip);

        const maxRows = Math.max(1, ...graph.edges.map(e => e.rowCount || 1));

        graph.edges.forEach(edge => {
            const sp = positions[edge.source];
            const tp = positions[edge.target];
            if (!sp || !tp) return;

            const x1 = tp.x + PAD + NODE_W;
            const y1 = tp.y + PAD + NODE_H / 2;
            const x2 = sp.x + PAD;
            const y2 = sp.y + PAD + NODE_H / 2;
            const mx = (x1 + x2) / 2;

            const rows  = Math.max(1, edge.rowCount || 1);
            const width = Math.max(1.5, Math.min(18, 1.5 + (Math.log10(rows + 1) / Math.log10(maxRows + 1)) * 16.5));

            // ── #3 Row estimate mismatch — colour edge red/amber when actual ≠ estimate for all executions >10× ──
            const targetNode   = nodeMap[edge.target];
            const estRows      = targetNode ? (targetNode.estimateRows || 0) : 0;
            const actRows      = targetNode ? (targetNode.actualRows   ?? null) : null;
            const avgRowSize   = targetNode ? (targetNode.avgRowSize   || 0)  : 0;
            const edgeStyle    = edgeMismatchStyle(targetNode);
            const edgeColor    = edgeStyle.color;
            const mismatchTip  = edgeStyle.tip;

            const path = document.createElementNS(SVG_NS, 'path');
            path.setAttribute('d',             `M ${x1} ${y1} C ${mx} ${y1} ${mx} ${y2} ${x2} ${y2}`);
            path.setAttribute('fill',          'none');
            path.style.stroke = edgeColor;    // style (not attribute) so var() resolves
            path.setAttribute('stroke-width',  mismatchTip ? Math.max(width, 3) : width);
            path.setAttribute('stroke-linecap', 'round');
            path.style.pointerEvents = 'stroke';
            path.style.cursor = 'pointer';
            // Data attrs used by collapse/expand toggle
            path.dataset.edgeSource = String(edge.source);
            path.dataset.edgeTarget = String(edge.target);

            // ── Edge hover tooltip content ────────────────────────────────────
            const srcNode = nodeMap[edge.source];
            const dstNode = nodeMap[edge.target];
            const dataBytes = rows * avgRowSize;
            const dataSizeStr = dataBytes >= 1048576
                ? (dataBytes / 1048576).toFixed(1) + ' MB'
                : dataBytes >= 1024
                    ? (dataBytes / 1024).toFixed(1) + ' KB'
                    : dataBytes.toFixed(0) + ' B';

            // Parser emits the column list as properties['Output'] (comma-joined) —
            // there is no outputList field on nodes.
            const outputProp = targetNode && targetNode.properties ? targetNode.properties['Output'] : null;
            let outputCols = null;
            if (outputProp) {
                const cols = outputProp.split(', ');
                outputCols = cols.slice(0, 8).join(', ') + (cols.length > 8 ? ` (+${cols.length - 8} more)` : '');
            }

            path.addEventListener('mouseenter', ev => {
                let html = `<div class="qp-edge-tip-title">Data Flow</div>`;
                html += `<table class="qp-edge-tip-table">`;
                if (srcNode) html += `<tr><td>From</td><td>${escHtml(srcNode.type || srcNode.physicalType || '')}</td></tr>`;
                if (dstNode) html += `<tr><td>To</td><td>${escHtml(dstNode.type || dstNode.physicalType || '')}</td></tr>`;
                html += `<tr><td>Est. Rows</td><td>${fmt(estRows || rows)}</td></tr>`;
                if (actRows !== null) html += `<tr><td>Actual Rows</td><td>${fmt(actRows)}</td></tr>`;
                if (avgRowSize > 0) html += `<tr><td>Row Size</td><td>${avgRowSize} B</td></tr>`;
                if (avgRowSize > 0) html += `<tr><td>Est. Data Size</td><td>${dataSizeStr}</td></tr>`;
                if (mismatchTip) html += `<tr><td colspan="2" style="color:var(--red);font-size:11px;">${mismatchTip}</td></tr>`;
                if (outputCols) html += `<tr><td>Output</td><td style="font-size:10px;max-width:220px;word-break:break-all;">${escHtml(outputCols)}</td></tr>`;
                html += `</table>`;
                edgeTip.innerHTML = html;
                edgeTip.style.display = 'block';
                const vp = container.getBoundingClientRect();
                const tipX = ev.clientX - vp.left + 14;
                const tipY = ev.clientY - vp.top  + 14;
                edgeTip.style.left = tipX + 'px';
                edgeTip.style.top  = tipY + 'px';
            });
            path.addEventListener('mousemove', ev => {
                const vp = container.getBoundingClientRect();
                edgeTip.style.left = (ev.clientX - vp.left + 14) + 'px';
                edgeTip.style.top  = (ev.clientY - vp.top  + 14) + 'px';
            });
            path.addEventListener('mouseleave', () => {
                edgeTip.style.display = 'none';
            });

            svg.appendChild(path);

            // Mismatch warning icon on the edge midpoint
            if (mismatchTip) {
                const warnG = document.createElementNS(SVG_NS, 'g');
                warnG.setAttribute('transform', `translate(${mx - 6},${(y1 + y2) / 2 - 7})`);
                const warnCirc = document.createElementNS(SVG_NS, 'circle');
                warnCirc.setAttribute('cx', '6'); warnCirc.setAttribute('cy', '7');
                warnCirc.setAttribute('r', '7');
                warnCirc.style.fill = edgeColor; warnCirc.setAttribute('opacity', '0.9');
                const warnTxt = document.createElementNS(SVG_NS, 'text');
                warnTxt.setAttribute('x', '6'); warnTxt.setAttribute('y', '11');
                warnTxt.setAttribute('text-anchor', 'middle');
                warnTxt.setAttribute('font-size', '9');
                warnTxt.setAttribute('font-weight', 'bold');
                warnTxt.setAttribute('fill', '#fff');
                warnTxt.textContent = '!';
                const warnTitle = document.createElementNS(SVG_NS, 'title');
                warnTitle.textContent = mismatchTip;
                warnG.append(warnCirc, warnTxt, warnTitle);
                svg.appendChild(warnG);
            }

            if (rows > 1) {
                const txt = document.createElementNS(SVG_NS, 'text');
                txt.setAttribute('x',           mx);
                txt.setAttribute('y',           (y1 + y2) / 2 - width / 2 - (mismatchTip ? 12 : 3));
                txt.setAttribute('text-anchor', 'middle');
                txt.setAttribute('font-size',   '9');
                txt.style.fill = mismatchTip ? edgeColor : '#888';
                txt.textContent = fmt(rows);
                svg.appendChild(txt);
            }
        });

        // ── Shared detail pane (one per render) ───────────────────────────────
        const pane = createPane(container);

        // ── Node divs ─────────────────────────────────────────────────────────
        // nodeElements map: nodeId → div element (for search highlight)
        const nodeElements = {};
        graph.nodes.forEach(node => {
            const pos    = positions[node.id];
            if (!pos) return;

            const displayPct = node._individualPct ?? node.relativeCost;
            const cc         = costColor(displayPct);

            const nx = pos.x + PAD;
            const ny = pos.y + PAD;

            const group = document.createElement('div');
            group.className = 'qp-v2-group';
            group.style.left = nx + 'px';
            group.style.top  = ny + 'px';

            const nodeDiv = document.createElement('div');
            nodeDiv.className = 'qp-node-v2';

            // Cost bar (top stripe)
            const bar = document.createElement('div');
            bar.className        = 'qp-v2-costbar';
            bar.style.background = cc;
            nodeDiv.appendChild(bar);

            // Body: icon + labels
            const body = document.createElement('div');
            body.className = 'qp-v2-body';

            const icon = document.createElement('div');
            icon.className  = iconClass(node.physicalType || node.type);
            icon.style.cssText = 'flex-shrink:0;width:32px;height:32px;position:relative;margin:0;';

            if (node.badges.includes('Warning') || node.badges.includes('CriticalWarning')) {
                const w = document.createElement('div');
                w.className = 'qp-iconwarn';
                icon.appendChild(w);
            }
            if (node.badges.includes('Parallelism')) {
                const p = document.createElement('div');
                p.className = 'qp-iconpar';
                icon.appendChild(p);
            }
            body.appendChild(icon);

            const labels = document.createElement('div');
            labels.className = 'qp-v2-labels';

            const nameEl = document.createElement('div');
            nameEl.className   = 'qp-v2-name';
            nameEl.textContent = node.physicalType || node.type;
            labels.appendChild(nameEl);

            if (node.subtext && node.subtext.length > 0) {
                const sub = document.createElement('div');
                sub.className   = 'qp-v2-sub';
                sub.textContent = node.subtext[0];
                labels.appendChild(sub);
            }

            // ── #7 Seek/scan predicate inline on node face ────────────────────
            const seekPred = node.properties && node.properties['Seek Predicate'];
            if (seekPred) {
                const predEl = document.createElement('div');
                predEl.className   = 'qp-v2-pred';
                predEl.title       = seekPred;
                // Truncate to fit: show first 38 chars
                predEl.textContent = seekPred.length > 38 ? seekPred.slice(0, 36) + '…' : seekPred;
                labels.appendChild(predEl);
            }

            const costEl = document.createElement('div');
            costEl.className   = 'qp-v2-cost';
            costEl.style.color = cc;
            costEl.textContent = 'Cost: ' + displayPct.toFixed(1) + '%';
            labels.appendChild(costEl);

            body.appendChild(labels);
            nodeDiv.appendChild(body);
            group.appendChild(nodeDiv);

            // ── Collapse/expand toggle (shown when node has children) ─────────
            const nodeChildren = childMap[node.id] || [];
            if (nodeChildren.length > 0) {
                const collapseBtn = document.createElement('div');
                collapseBtn.className = 'qp-v2-collapse-btn';
                collapseBtn.title     = 'Collapse subtree';
                collapseBtn.innerHTML = '−';
                collapseBtn.dataset.collapsed = 'false';
                // Positioned left of the node — the button sits on the connector edge
                collapseBtn.addEventListener('click', (e) => {
                    e.stopPropagation();
                    const isCollapsed = collapseBtn.dataset.collapsed === 'true';
                    // Collect all descendant node IDs (a loop: descendantsOf)
                    const descendants = descendantsOf(node.id, childMap);
                    descendants.forEach(did => {
                        const el = wrap.querySelector(`[data-nodeid="${did}"]`);
                        if (el) el.style.visibility = isCollapsed ? 'visible' : 'hidden';
                    });
                    // Hide edges by toggling SVG paths that connect to hidden nodes.
                    // dataset values are strings — stringify the ids or has() never matches.
                    const hiddenSet = new Set((isCollapsed ? [] : descendants).map(String));
                    svg.querySelectorAll('[data-edge-source]').forEach(path => {
                        const src = path.dataset.edgeSource;
                        const tgt = path.dataset.edgeTarget;
                        if (hiddenSet.has(src) || hiddenSet.has(tgt)) {
                            path.style.visibility = isCollapsed ? 'visible' : 'hidden';
                        }
                    });
                    collapseBtn.dataset.collapsed = isCollapsed ? 'false' : 'true';
                    collapseBtn.innerHTML         = isCollapsed ? '−' : '+';
                    collapseBtn.title             = isCollapsed ? 'Collapse subtree' : 'Expand subtree';
                });
                group.appendChild(collapseBtn);
            }

            group.dataset.nodeid = String(node.id);
            wrap.appendChild(group);

            // ── Hover events → shared pane ────────────────────────────────────
            nodeDiv.addEventListener('click', (ev) => { 
                showPane(pane, node, nodeDiv); 
                document.querySelectorAll('.qp-node-v2').forEach(el => el.classList.remove('pinned'));
                nodeDiv.classList.add('pinned');
            });
            // The docked sidebar is click-to-pin — it must NOT fade on mouseleave.
            // Only the floating hover pane fades.
            nodeDiv.addEventListener('mouseleave', () => {
                if (pane.id !== 'qp-sidebar') startFade(pane);
            });

            // ── #12 Right-click copy node properties ──────────────────────────
            nodeDiv.addEventListener('contextmenu', ev => {
                ev.preventDefault();
                const rows = buildRows(node, node._individualPct ?? node.relativeCost);
                const text = (node.physicalType || node.type) + '\n'
                    + rows.filter(([, v]) => v != null && v !== '')
                          .map(([k, v]) => k.padEnd(22) + v)
                          .join('\n');
                copyToClipboard(text);
                // Brief visual feedback on the node
                nodeDiv.style.outline = '2px solid var(--accent, #2196f3)';
                setTimeout(() => { nodeDiv.style.outline = ''; }, 900);
            });

            // Register for search highlight
            nodeElements[node.id] = nodeDiv;
        });

        // Expose node elements so the public API setSearchTerm() can reach them,
        // and re-apply any active search after a statement-tab re-render.
        _currentNodeElements = nodeElements;
        if (_currentSearchTerm) applySearchHighlight(_currentSearchTerm);

        // ── Pan / zoom state ──────────────────────────────────────────────────
        let _tx = 0, _ty = 0, _scale = 1;
        let _dragging = false, _lastX = 0, _lastY = 0;

        function applyXform() {
            wrap.style.transform = `translate(${_tx}px,${_ty}px) scale(${_scale})`;
            updateMinimap();
        }

        function clampScale(s) { return Math.max(0.12, Math.min(5, s)); }

        // Zoom centred on a viewport-relative point (vx, vy)
        function zoomAt(vx, vy, factor) {
            const ns = clampScale(_scale * factor);
            _tx = vx - (vx - _tx) * (ns / _scale);
            _ty = vy - (vy - _ty) * (ns / _scale);
            _scale = ns;
            applyXform();
        }

        function resetFit() {
            _tx = 0; _ty = 0; _scale = 1;
            applyXform();
        }

        // Wheel zoom
        viewport.addEventListener('wheel', e => {
            e.preventDefault();
            const r   = viewport.getBoundingClientRect();
            const f   = e.deltaY < 0 ? 1.12 : 1 / 1.12;
            zoomAt(e.clientX - r.left, e.clientY - r.top, f);
        }, { passive: false });

        // Drag pan
        viewport.addEventListener('mousedown', e => {
            if (e.button !== 0) return;
            _dragging = true;
            _lastX = e.clientX; _lastY = e.clientY;
            viewport.style.cursor = 'grabbing';
            e.preventDefault();
        });

        // Listen on window so drag continues even if cursor leaves viewport
        const onMove = e => {
            if (!_dragging) return;
            _tx += e.clientX - _lastX;
            _ty += e.clientY - _lastY;
            _lastX = e.clientX; _lastY = e.clientY;
            applyXform();
        };
        const onUp = () => {
            if (_dragging) { _dragging = false; viewport.style.cursor = ''; }
        };
        window.addEventListener('mousemove', onMove);
        window.addEventListener('mouseup',   onUp);

        // Double-click to reset
        viewport.addEventListener('dblclick', resetFit);

        // Toolbar buttons
        toolbar.addEventListener('click', e => {
            const btn = e.target.closest('[data-action]');
            if (!btn) return;
            const r = viewport.getBoundingClientRect();
            const cx = r.width / 2, cy = r.height / 2;
            if      (btn.dataset.action === 'zoomin')  zoomAt(cx, cy, 1.25);
            else if (btn.dataset.action === 'zoomout') zoomAt(cx, cy, 1 / 1.25);
            else if (btn.dataset.action === 'fit')     resetFit();
        });

        // ── #11 Keyboard shortcuts for zoom/pan ───────────────────────────────
        // A COMPONENT-LOCAL exception to the app-wide key list in MainLayout.HandleKeyDown (Ctrl+K,
        // ? and Esc only; ruled 2026-09-22, lane ui-kill-and-shortcuts). Ctrl + plus, minus and 0 zoom
        // and fit the plan canvas, the canvas-zoom convention, and the viewer's own buttons do the same.
        // The listener is on window but returns once this viewport leaves the DOM, so it acts only while
        // a plan is on screen. While one is, it takes those keys from the browser's page zoom and the
        // arrow keys from page scrolling, anywhere outside an input (recorded, not changed, by that lane).
        const onKey = e => {
            // Only handle when the viewport (or its children) are focused/visible
            // and no input element is focused
            if (document.activeElement && ['INPUT','TEXTAREA','SELECT'].includes(document.activeElement.tagName)) return;
            if (!viewport.isConnected) return;
            const r  = viewport.getBoundingClientRect();
            const cx = r.width / 2, cy = r.height / 2;
            const PAN_STEP = 60;
            switch (e.key) {
                case '+': case '=':
                    if (e.ctrlKey || e.metaKey) { e.preventDefault(); zoomAt(cx, cy, 1.25); }
                    break;
                case '-':
                    if (e.ctrlKey || e.metaKey) { e.preventDefault(); zoomAt(cx, cy, 1 / 1.25); }
                    break;
                case '0':
                    if (e.ctrlKey || e.metaKey) { e.preventDefault(); resetFit(); }
                    break;
                case 'ArrowLeft':  e.preventDefault(); _tx += PAN_STEP; applyXform(); break;
                case 'ArrowRight': e.preventDefault(); _tx -= PAN_STEP; applyXform(); break;
                case 'ArrowUp':    e.preventDefault(); _ty += PAN_STEP; applyXform(); break;
                case 'ArrowDown':  e.preventDefault(); _ty -= PAN_STEP; applyXform(); break;
            }
        };
        window.addEventListener('keydown', onKey);

        // ── #6 Search highlight ───────────────────────────────────────────────
        // nodeElements map: nodeId → div element (for highlight)
        // (declared above before node loop; populated during node div build)

        // ── #10 Minimap ───────────────────────────────────────────────────────
        // Only show minimap when there are enough nodes to warrant it (>= 8)
        let minimapEl = null, mmViewport = null;
        const MINIMAP_W = 160, MINIMAP_H = 100;
        if (graph.nodes.length >= 8) {
            minimapEl = document.createElement('div');
            minimapEl.className = 'qp-v2-minimap';
            minimapEl.title = 'Minimap — drag the viewport rectangle to pan';

            const mmSvg = document.createElementNS(SVG_NS, 'svg');
            mmSvg.setAttribute('width', MINIMAP_W);
            mmSvg.setAttribute('height', MINIMAP_H);

            const scaleX = MINIMAP_W / canvasW;
            const scaleY = MINIMAP_H / canvasH;
            const mmScale = Math.min(scaleX, scaleY);

            // Draw node rects on minimap
            graph.nodes.forEach(n => {
                const p = positions[n.id];
                if (!p) return;
                const rect = document.createElementNS(SVG_NS, 'rect');
                rect.setAttribute('x',      (p.x + PAD) * mmScale);
                rect.setAttribute('y',      (p.y + PAD) * mmScale);
                rect.setAttribute('width',  NODE_W * mmScale);
                rect.setAttribute('height', NODE_H * mmScale);
                rect.style.fill = costColor(n._individualPct ?? n.relativeCost);
                rect.setAttribute('opacity', '0.7');
                mmSvg.appendChild(rect);
            });

            // Viewport rectangle (draggable)
            mmViewport = document.createElementNS(SVG_NS, 'rect');
            mmViewport.setAttribute('fill',   'none');
            mmViewport.setAttribute('stroke', '#fff');
            mmViewport.setAttribute('stroke-width', '1.5');
            mmViewport.setAttribute('rx', '2');
            mmSvg.appendChild(mmViewport);

            minimapEl.appendChild(mmSvg);
            viewport.appendChild(minimapEl);

            // Minimap drag to pan
            let mmDragging = false;
            mmSvg.addEventListener('mousedown', ev => {
                mmDragging = true;
                ev.preventDefault();
                ev.stopPropagation();
            });
            window.addEventListener('mousemove', ev => {
                if (!mmDragging) return;
                const mmRect = mmSvg.getBoundingClientRect();
                const relX   = (ev.clientX - mmRect.left) / mmScale;
                const relY   = (ev.clientY - mmRect.top)  / mmScale;
                const vw     = viewport.clientWidth;
                const vh     = viewport.clientHeight;
                // Centre the viewport rectangle on the clicked minimap point
                _tx = -(relX * _scale - vw / 2);
                _ty = -(relY * _scale - vh / 2);
                applyXform();
            });
            window.addEventListener('mouseup', () => { mmDragging = false; });
        }

        function updateMinimap() {
            if (!minimapEl || !mmViewport) return;
            const scaleX  = MINIMAP_W / canvasW;
            const scaleY  = MINIMAP_H / canvasH;
            const mmScale = Math.min(scaleX, scaleY);
            const vw = viewport.clientWidth;
            const vh = viewport.clientHeight;
            // Viewport rect in canvas coords
            const vLeft = -_tx / _scale;
            const vTop  = -_ty / _scale;
            const vW    = vw / _scale;
            const vH    = vh / _scale;
            mmViewport.setAttribute('x',      Math.max(0, vLeft * mmScale));
            mmViewport.setAttribute('y',      Math.max(0, vTop  * mmScale));
            mmViewport.setAttribute('width',  vW * mmScale);
            mmViewport.setAttribute('height', vH * mmScale);
        }
        updateMinimap();

        // Cleanup listeners when container is re-used (next plan render clears innerHTML)
        const obs = new MutationObserver(() => {
            if (!viewport.isConnected) {
                window.removeEventListener('mousemove', onMove);
                window.removeEventListener('mouseup',   onUp);
                window.removeEventListener('keydown',   onKey);
                obs.disconnect();
            }
        });
        obs.observe(container, { childList: true });
    }

    // ── Per-render search highlight state (module-level so setSearchTerm can reach it) ──
    let _currentNodeElements = {};   // nodeId → div (written by render())
    let _currentSearchTerm   = '';
    let _compactView         = false;

    // ── No-Pants .NET reference for index execution ───────────────────────────
    let _dotNetRef = null;
    // Whether "Execute on server" may be offered: set by QueryPlanModal (No-Pants && run_scripts &&
    // a live connection). False until C# says otherwise, and reset when the ref is cleared.
    let _indexExecutionAvailable = false;

    function applySearchHighlight(term) {
        _currentSearchTerm = term;
        const lc = (term || '').toLowerCase().trim();
        Object.values(_currentNodeElements).forEach(div => {
            if (!lc) {
                div.style.outline     = '';
                div.style.opacity     = '';
                div.style.zIndex      = '';
            } else {
                // Match against operator name text inside the node
                const nameEl = div.querySelector('.qp-v2-name');
                const text   = (nameEl ? nameEl.textContent : '').toLowerCase();
                if (text.includes(lc)) {
                    div.style.outline = '2px solid var(--accent, #2196f3)';
                    div.style.opacity = '1';
                    div.style.zIndex  = '10';
                } else {
                    div.style.outline = '';
                    div.style.opacity = '0.35';
                    div.style.zIndex  = '';
                }
            }
        });
    }

    // ── Public API ────────────────────────────────────────────────────────────

    // Per-render plan XML store (for .sqlplan download)
    let _currentPlanXml = null;

    return {
        showPlan: function (containerId, jsonData, planXml) {
            const container = document.getElementById(containerId);
            if (!container) return;
            container.innerHTML = '';
            _currentNodeElements = {};
            _currentSearchTerm   = '';
            _currentPlanXml      = planXml || null;
            try {
                const parsed = typeof jsonData === 'string' ? JSON.parse(jsonData) : jsonData;
                // ParseToJson now returns an array; handle both array (new) and object (legacy)
                const graphs = Array.isArray(parsed) ? parsed : [parsed];

                // Store all graphs for switching
                window._qpCurrentGraphs = graphs;
                window._qpRenderStatement = function(index) {
                    let activeTab = null;
                    document.querySelectorAll('.qp-stmt-tab').forEach((t, i) => {
                        const isActive = i === index;
                        t.classList.toggle('active', isActive);
                        if (isActive) activeTab = t;
                    });
                    // Scroll the active tab into view inside the (overflow-x: auto)
                    // tab bar so keyboard / prev-next nav doesn't strand the user
                    // on an off-screen statement when there are >10 tabs.
                    if (activeTab && typeof activeTab.scrollIntoView === 'function') {
                        activeTab.scrollIntoView({ inline: 'nearest', block: 'nearest', behavior: 'smooth' });
                    }
                    const renderContainer = document.getElementById('qp-render-container');
                    if (!renderContainer) return;
                    renderContainer.innerHTML = '';
                    _currentNodeElements = {};
                    render(renderContainer, graphs[index]);
                    window._qpActiveStatementIndex = index;
                };

                // Auto select highest cost statement by default
                let highestCostIndex = 0;
                let highestCostValue = 0;
                graphs.forEach((graph, idx) => {
                    const pct = typeof graph.batchPct === 'number' ? graph.batchPct : 0;
                    if (pct > highestCostValue) {
                        highestCostValue = pct;
                        highestCostIndex = idx;
                    }
                });
                window._qpActiveStatementIndex = highestCostIndex;

                // Statement tab bar — always shown (single or multi), placed OUTSIDE
                // #qp-container (which uses overflow:hidden for pan/zoom) so tabs aren't clipped.
                // We insert it as a sibling before the container in .query-plan-modal-body.
                {
                    // Remove any previously injected tab bar (re-render guard).
                    // The bar may live one level above the canvas row — search the modal body.
                    const tabHost = container.closest('.query-plan-modal-body') || container.parentElement;
                    const existingTabBar = tabHost
                        ? tabHost.querySelector('.qp-v2-statement-tabs')
                        : null;
                    if (existingTabBar) existingTabBar.remove();

                    const tabBar = document.createElement('div');
                    tabBar.className = 'qp-v2-statement-tabs';

                    // ── Prev / Next nav buttons ──────────────────────────────
                    const btnPrev = document.createElement('button');
                    btnPrev.className = 'qp-stmt-nav';
                    btnPrev.innerHTML = '&#8249;';
                    btnPrev.title = 'Previous statement';
                    tabBar.appendChild(btnPrev);

                    graphs.forEach((graph, idx) => {
                        const tab = document.createElement('div');
                        const pct = typeof graph.batchPct === 'number' ? graph.batchPct : 0;
                        const pctFixed = pct.toFixed(0);
                        // Label = first real token: strip block comments and leading ;/whitespace
                        const cleaned = (graph.query || '').replace(/\/\*[\s\S]*?\*\//g, ' ').replace(/^[\s;]+/, '');
                        const opType = cleaned ? cleaned.split(/\s+/)[0].toUpperCase().substring(0, 12) : 'STATEMENT';

                        // Count warnings for this statement
                        let warningCount = 0;
                        if (graph.summary?.warnings) warningCount = graph.summary.warnings.length;

                        // Cost color coding matches operator highlighting thresholds
                        let costClass = '';
                        if (pct >= 50) costClass = 'cost-high';
                        else if (pct >= 20) costClass = 'cost-medium';
                        else if (pct >= 5) costClass = 'cost-low';

                        const classes = ['qp-stmt-tab'];
                        if (idx === highestCostIndex) classes.push('active');
                        if (costClass) classes.push(costClass);
                        tab.className = classes.join(' ');

                        // textContent (not innerHTML) — opType comes from plan XML
                        const numEl  = document.createElement('span');
                        numEl.className  = 'stmt-tab-num';  numEl.textContent  = String(idx + 1);
                        const typeEl = document.createElement('span');
                        typeEl.className = 'stmt-tab-type'; typeEl.textContent = opType;
                        const pctEl  = document.createElement('span');
                        pctEl.className  = 'stmt-tab-cost'; pctEl.textContent  = pctFixed + '%';
                        tab.append(numEl, typeEl, pctEl);
                        if (warningCount > 0) {
                            const badge = document.createElement('span');
                            badge.className = 'stmt-tab-badge';
                            badge.textContent = String(warningCount);
                            tab.appendChild(badge);
                        }
                        tab.title = graph.query || `Statement ${idx + 1}`;
                        tab.onclick = () => window._qpRenderStatement(idx);
                        tabBar.appendChild(tab);
                    });

                    const btnNext = document.createElement('button');
                    btnNext.className = 'qp-stmt-nav';
                    btnNext.innerHTML = '&#8250;';
                    btnNext.title = 'Next statement';
                    tabBar.appendChild(btnNext);

                    // Wire up prev/next
                    btnPrev.onclick = () => {
                        const cur = window._qpActiveStatementIndex ?? 0;
                        if (cur > 0) window._qpRenderStatement(cur - 1);
                    };
                    btnNext.onclick = () => {
                        const cur = window._qpActiveStatementIndex ?? 0;
                        if (cur < graphs.length - 1) window._qpRenderStatement(cur + 1);
                    };
                    const updateNavBtns = () => {
                        const cur = window._qpActiveStatementIndex ?? 0;
                        btnPrev.disabled = cur === 0;
                        btnNext.disabled = cur === graphs.length - 1;
                    };
                    updateNavBtns();

                    // Keyboard navigation — Left/Right arrow keys cycle tabs
                    tabBar.addEventListener('keydown', (e) => {
                        if (e.key === 'ArrowLeft') {
                            const cur = window._qpActiveStatementIndex ?? 0;
                            if (cur > 0) { window._qpRenderStatement(cur - 1); e.preventDefault(); }
                        } else if (e.key === 'ArrowRight') {
                            const cur = window._qpActiveStatementIndex ?? 0;
                            if (cur < graphs.length - 1) { window._qpRenderStatement(cur + 1); e.preventDefault(); }
                        }
                    });
                    // Make the tab bar focusable for keyboard nav
                    tabBar.tabIndex = 0;
                    tabBar.setAttribute('role', 'tablist');
                    tabBar.setAttribute('aria-label', 'Statement tabs');
                    // Patch _qpRenderStatement to also update nav button state
                    const _origRender = window._qpRenderStatement;
                    window._qpRenderStatement = function(index) {
                        _origRender(index);
                        updateNavBtns();
                    };

                    // Insert tab bar ABOVE the canvas row. Modal body is a flex COLUMN:
                    // [tab bar] then [.qp-body-row = canvas + right sidebar], so the bar
                    // must be a sibling of the row, not of the canvas (which would make
                    // it a vertical strip inside the row).
                    const rowEl = container.parentElement;
                    if (rowEl && rowEl.classList.contains('qp-body-row') && rowEl.parentElement) {
                        rowEl.parentElement.insertBefore(tabBar, rowEl);
                    } else if (rowEl) {
                        rowEl.insertBefore(tabBar, container);
                    } else {
                        container.appendChild(tabBar);
                    }
                }
                
                // Main render container
                const renderContainer = document.createElement('div');
                renderContainer.id = 'qp-render-container';
                renderContainer.className = 'qp-render-container';
                if (_compactView) renderContainer.classList.add('qp-v2-compact');
                container.appendChild(renderContainer);
                
                // Render highest cost statement initially
                render(renderContainer, graphs[highestCostIndex]);
                
            } catch (e) {
                container.innerHTML =
                    '<p style="color:#f44336;padding:16px;">Failed to render query plan: ' + escHtml(e.message) + '</p>';
            }
        },

        showParseError: function (containerId, message) {
            const container = document.getElementById(containerId);
            if (!container) return;
            container.innerHTML = `
                <div style="color:#f44336;padding:24px;font-size:12px;font-family:Consolas,monospace;">
                    <p><strong>Plan parser error:</strong> ${escHtml(message || 'unknown error')}</p>
                    <p style="opacity:0.7;margin-top:12px;">
                        This usually occurs with:<br>
                        • UTF-16 encoded plans<br>
                        • SQL Server 2012 and older showplan schema<br>
                        • Corrupted / truncated plan XML<br>
                        • Plans with no execution operators
                    </p>
                    <p style="margin-top:16px;">
                        You can still download the raw .sqlplan file and open it in SSMS.
                    </p>
                </div>
            `;
        },

        clearPlan: function (containerId) {
            const el = document.getElementById(containerId);
            if (el) {
                el.innerHTML = '';
                // Remove tab bar that was inserted as sibling outside the container
                const tabHost = el.closest('.query-plan-modal-body') || el.parentElement;
                if (tabHost) {
                    const tabBar = tabHost.querySelector('.qp-v2-statement-tabs');
                    if (tabBar) tabBar.remove();
                }
            }
            _currentNodeElements = {};
            _currentPlanXml      = null;
            // Clean up multi-statement state
            delete window._qpCurrentGraphs;
            delete window._qpActiveStatementIndex;
            delete window._qpRenderStatement;
        },

        setUseV2Icons: function (enabled) {
            USE_V2_ICONS = !!enabled;
        },

        // Compact view — hides secondary node text (object subtext + inline
        // predicate) via the .qp-v2-compact class; layout stays intact.
        setCompactView: function (enabled) {
            _compactView = !!enabled;
            const rc = document.getElementById('qp-render-container');
            if (rc) rc.classList.toggle('qp-v2-compact', _compactView);
        },

        // ── #6 Search highlight ───────────────────────────────────────────────
        setSearchTerm: function (term) {
            applySearchHighlight(term);
        },

        // ── Register the .NET reference (index preview + No-Pants execution) ──
        setDotNetRef: function (ref) {
            _dotNetRef = ref || null;
            if (!_dotNetRef) _indexExecutionAvailable = false;
        },

        // ── Whether the index "Execute on server" button may be offered (index-ddl-guardrails) ──
        setIndexExecutionAvailable: function (available) {
            _indexExecutionAvailable = available === true;
        },

        // ── F-B: re-resolve every rendered preview after an option changes ───
        // Called from QueryPlanModal's @bind:after handlers. Without it the preview would be
        // byte-accurate only until the operator ticked a box — the same defect, one click later.
        refreshOptionPreviews: function () {
            const els = document.querySelectorAll('[' + QP_TEMPLATE_ATTR + ']');
            els.forEach(el => {
                const template = el.getAttribute(QP_TEMPLATE_ATTR) || '';
                resolveOptions(template).then(resolved => { el.textContent = resolved; });
            });
        },

        // ── #9 Download .sqlplan ──────────────────────────────────────────────
        downloadSqlplan: function (xml) {
            const blob = new Blob([xml || _currentPlanXml || ''], { type: 'application/xml' });
            const url  = URL.createObjectURL(blob);
            const a    = document.createElement('a');
            a.href     = url;
            a.download = 'query-plan.sqlplan';
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            URL.revokeObjectURL(url);
        },

        // Test seams only (QueryPlanV2LayoutScriptTests runs them under Node); the viewer never calls them.
        _computeLayout: computeLayout,
        _shiftSubtree: shiftSubtree,
        _descendantsOf: descendantsOf
    };
})();
