/* In the name of God, the Merciful, the Compassionate */

/**
 * Code Hotspots — squarified treemap of database -> object -> statement.
 * Pure DOM (no canvas, no external deps) so tile click + tooltip behave like
 * normal HTML. Squarify algorithm = Bruls/Huijsen/van Wijk 2000.
 */
window.codeHotspots = (function () {
    'use strict';

    var MAX_TILES = 100; // largest tiles drawn; the rest share one tile

    var _instances = {}; // containerId -> { dotnetRef, tipEl, lastNodes, lastMetric }
    var _tip = null;

    function ensureTip() {
        if (_tip) return _tip;
        _tip = document.createElement('div');
        _tip.className = 'hot-tip';
        _tip.style.cssText =
            'position:fixed;pointer-events:none;z-index:9999;display:none;' +
            'background:rgba(15,23,42,0.96);border:1px solid rgba(99,102,241,0.5);' +
            'border-radius:6px;padding:8px 10px;font-size:11px;color:#e2e8f0;' +
            'line-height:1.55;max-width:320px;box-shadow:0 6px 22px rgba(0,0,0,0.65);';
        document.body.appendChild(_tip);
        return _tip;
    }
    function showTip(x, y, html) {
        var t = ensureTip();
        t.innerHTML = html;
        t.style.display = 'block';
        var tw = t.offsetWidth, th = t.offsetHeight;
        t.style.left = Math.min(x + 14, window.innerWidth  - tw - 8) + 'px';
        t.style.top  = Math.min(y + 14, window.innerHeight - th - 8) + 'px';
    }
    function hideTip() { if (_tip) _tip.style.display = 'none'; }

    function init(containerId, dotnetRef) {
        var el = document.getElementById(containerId);
        if (!el) return;
        _instances[containerId] = { dotnetRef: dotnetRef, lastNodes: null, lastMetric: 'cpu' };
        // Re-layout on resize (debounced)
        var t;
        var onResize = function () {
            clearTimeout(t);
            t = setTimeout(function () {
                var inst = _instances[containerId];
                if (inst && inst.lastNodes) {
                    render(containerId, inst.lastNodes, inst.lastMetric);
                }
            }, 80);
        };
        window.addEventListener('resize', onResize);
        _instances[containerId].onResize = onResize;
    }

    function dispose(containerId) {
        var inst = _instances[containerId];
        if (inst && inst.onResize) window.removeEventListener('resize', inst.onResize);
        var el = document.getElementById(containerId);
        if (el) el.innerHTML = '';
        delete _instances[containerId];
    }

    function render(containerId, nodes, metric) {
        var el = document.getElementById(containerId);
        var inst = _instances[containerId];
        if (!el || !inst) return;
        inst.lastNodes = nodes;
        inst.lastMetric = metric;

        var W = el.clientWidth, H = el.clientHeight;
        if (W < 10 || H < 10) {
            // container not laid out yet — try again
            setTimeout(function () { render(containerId, nodes, metric); }, 60);
            return;
        }

        // sort desc by value, normalise zero/negative to a tiny floor
        var data = nodes.slice().filter(function (n) { return n && isFinite(n.value) && n.value > 0; });
        data.sort(function (a, b) { return b.value - a.value; });
        if (data.length === 0) {
            el.innerHTML = '<div class="hot-empty">No data.</div>';
            return;
        }
        // inst.lastNodes keeps the raw list, so a re-render caps it afresh.
        data = capTiles(data, MAX_TILES);

        var rects = squarify(data, { x: 0, y: 0, w: W, h: H });

        // build DOM
        el.innerHTML = '';
        var frag = document.createDocumentFragment();
        rects.forEach(function (r) {
            var d = r.node;
            var t = document.createElement('div');
            t.className = 'hot-tile hot-tile-' + (d.kind || 'x');
            t.style.left = r.x + 'px';
            t.style.top = r.y + 'px';
            t.style.width = Math.max(1, r.w - 2) + 'px';
            t.style.height = Math.max(1, r.h - 2) + 'px';
            t.style.background = d.color || '#334155';
            t.dataset.id = d.id;
            t.dataset.name = d.name;
            t.dataset.kind = d.kind;

            // label only fits if rect big enough
            if (r.w > 70 && r.h > 28) {
                var lbl = document.createElement('div');
                lbl.className = 'hot-tile-label';
                lbl.textContent = d.name;
                t.appendChild(lbl);
                if (r.h > 50 && d.sublabel) {
                    var sub = document.createElement('div');
                    sub.className = 'hot-tile-sublabel';
                    sub.textContent = d.sublabel;
                    t.appendChild(sub);
                }
            }
            t.addEventListener('mouseenter', function (ev) {
                if (d.tip) showTip(ev.clientX, ev.clientY, d.tip);
            });
            t.addEventListener('mousemove', function (ev) {
                if (d.tip) showTip(ev.clientX, ev.clientY, d.tip);
            });
            t.addEventListener('mouseleave', hideTip);
            if (d.kind === 'more') { frag.appendChild(t); return; } // the remainder tile opens nothing
            t.addEventListener('click', function () {
                hideTip();
                if (inst.dotnetRef) {
                    inst.dotnetRef.invokeMethodAsync('OnTileClicked', d.id, d.name, d.kind);
                }
            });
            frag.appendChild(t);
        });
        el.appendChild(frag);
    }

    // ── Tile cap ──────────────────────────────────────────────────────────
    // `sorted` is filtered and sorted by value, largest first. Keeps the `max` largest and, when more exist,
    // appends ONE tile for the rest at its true value (drawn last). Its tip is built from numbers only.
    function capTiles(sorted, max) {
        if (sorted.length <= max) return sorted.slice();
        var total = 0, rest = 0, k;
        for (k = 0; k < sorted.length; k++) total += sorted[k].value;
        for (k = max; k < sorted.length; k++) rest += sorted[k].value;
        var count = sorted.length - max;
        var pct = (rest / total * 100).toFixed(1);
        if (pct === '0.0') pct = '<0.1';
        else if (pct === '100.0') pct = '>99.9';
        var out = sorted.slice(0, max);
        out.push({
            id: '', name: count + ' more', kind: 'more', value: rest, color: '#475569',
            tip: count + ' smaller items not drawn, ' + pct + '% of the total'
        });
        return out;
    }

    // ── Squarified treemap (Bruls/Huijsen/van Wijk) ───────────────────────
    // A loop, not recursion: stack depth stays flat whatever the tile count. The row's sum, max and min are
    // kept as it grows (sum in row order, index 0 upward), so each step is O(1) and the floats match a
    // per-step recount exactly. Guard: CodeHotspotsTreemapScriptTests (golden rectangles against the frozen
    // recursive version, and a small-stack run).
    function squarify(items, rect) {
        var total = 0;
        items.forEach(function (i) { total += i.value; });
        var area = rect.w * rect.h;
        if (total === 0 || area === 0) return [];
        var scale = area / total;
        var queue = items.map(function (i) { return { node: i, scaled: i.value * scale }; });

        var out = [];
        var row = [], rowSum = 0, rowMax = -Infinity, rowMin = Infinity;
        var i = 0, n = queue.length;
        while (i < n) {
            var w = shortestSide(rect);
            if (w <= 0) return out; // Nothing more to draw
            var s = queue[i].scaled;
            var withSum = rowSum + s;
            var withMax = s > rowMax ? s : rowMax;
            var withMin = s < rowMin ? s : rowMin;
            // Add to current row only if it does NOT make the worst aspect ratio worse.
            if (row.length === 0 || worstRatio(withSum, withMax, withMin, w) <= worstRatio(rowSum, rowMax, rowMin, w)) {
                row.push(queue[i]);
                rowSum = withSum; rowMax = withMax; rowMin = withMin;
                i++;
            } else {
                // Flush current row, reduce rect, retry the same head on a new row
                rect = layoutRow(row, rect, out);
                row = []; rowSum = 0; rowMax = -Infinity; rowMin = Infinity;
            }
        }
        if (row.length > 0) layoutRow(row, rect, out);
        return out;
    }

    function shortestSide(rr) { return Math.min(rr.w, rr.h); }

    // Worst aspect ratio of a row with sum `s`, largest `rmax`, smallest `rmin`, laid along `w` (the short side).
    function worstRatio(s, rmax, rmin, w) {
        if (s === 0) return Infinity;
        var w2 = w * w;
        var s2 = s * s;
        return Math.max((w2 * rmax) / s2, s2 / (w2 * rmin));
    }

    // Place tiles in `row` along the short side of `rect`. Returns the remaining rect.
    function layoutRow(row, rect, out) {
        var sum = 0;
        for (var k = 0; k < row.length; k++) sum += row[k].scaled;
        if (sum <= 0) return rect;
        var w = shortestSide(rect);
        var thick = sum / w; // perpendicular thickness consumed off the long side
        var x = rect.x, y = rect.y;

        if (rect.w <= rect.h) {
            // short side = w; lay tiles left→right; thickness consumes from top
            for (var k = 0; k < row.length; k++) {
                var width = row[k].scaled / thick;
                out.push({ node: row[k].node, x: x, y: y, w: width, h: thick });
                x += width;
            }
            return { x: rect.x, y: rect.y + thick, w: rect.w, h: rect.h - thick };
        } else {
            // short side = h; lay tiles top→bottom; thickness consumes from left
            for (var k = 0; k < row.length; k++) {
                var height = row[k].scaled / thick;
                out.push({ node: row[k].node, x: x, y: y, w: thick, h: height });
                y += height;
            }
            return { x: rect.x + thick, y: rect.y, w: rect.w - thick, h: rect.h };
        }
    }

    // _squarify and _capTiles are pure (no DOM); exposed for the Node layout test only.
    return { init: init, dispose: dispose, render: render, _squarify: squarify, _capTiles: capTiles };
})();
