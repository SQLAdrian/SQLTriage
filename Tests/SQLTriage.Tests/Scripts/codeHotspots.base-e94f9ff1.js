/* In the name of God, the Merciful, the Compassionate */

/*
 * FROZEN PRE-FIX LAYOUT, kept ONLY as the golden oracle for codeHotspots.layout.test.js. Never shipped, never
 * loaded by the app. The body below is lines 134-213 of wwwroot/scripts/codeHotspots.js at dev e94f9ff1, copied
 * verbatim: the recursive squarify the loop replaced. The test asserts the loop returns the same rectangles
 * (=== on node, x, y, w, h, same order) on every input this version finishes. Do not edit the body; a change here
 * moves the oracle, not the code under test.
 */
(function () {
    'use strict';

    // ── Squarified treemap (Bruls/Huijsen/van Wijk) ───────────────────────
    function squarify(items, rect) {
        var total = 0;
        items.forEach(function (i) { total += i.value; });
        var area = rect.w * rect.h;
        if (total === 0 || area === 0) return [];
        var scale = area / total;
        var queue = items.map(function (i) { return { node: i, scaled: i.value * scale }; });

        var out = [];
        squarifyStep(queue, [], rect, out);
        return out;
    }

    function shortestSide(rr) { return Math.min(rr.w, rr.h); }

    // Worst aspect ratio of the row if its tiles were laid along `w` (the short side).
    function worstRatio(row, w) {
        if (row.length === 0) return Infinity;
        var rmax = -Infinity, rmin = Infinity, s = 0;
        for (var k = 0; k < row.length; k++) {
            if (row[k].scaled > rmax) rmax = row[k].scaled;
            if (row[k].scaled < rmin) rmin = row[k].scaled;
            s += row[k].scaled;
        }
        if (s === 0) return Infinity;
        var w2 = w * w;
        var s2 = s * s;
        return Math.max((w2 * rmax) / s2, s2 / (w2 * rmin));
    }

    function squarifyStep(queue, row, rect, out) {
        if (queue.length === 0) {
            if (row.length > 0) layoutRow(row, rect, out);
            return;
        }
        var w = shortestSide(rect);
        if (w <= 0) {
            // Nothing more to draw
            return;
        }
        var head = queue[0];
        var rowWith = row.concat([head]);
        // Add to current row only if it does NOT make the worst aspect ratio worse.
        if (row.length === 0 || worstRatio(rowWith, w) <= worstRatio(row, w)) {
            squarifyStep(queue.slice(1), rowWith, rect, out);
        } else {
            // Flush current row, reduce rect, recurse with same queue (head not yet placed)
            var newRect = layoutRow(row, rect, out);
            squarifyStep(queue, [], newRect, out);
        }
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

    module.exports = { squarify: squarify };
})();
