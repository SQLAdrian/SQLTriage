/* In the name of God, the Merciful, the Compassionate */

/*
 * FROZEN ORACLE for queryPlanV2.layout.test.js: the recursive plan-tree layout of wwwroot/scripts/queryPlanV2.js as it
 * was at dev 19f55304 (lane bundle-code-hotspots-and-plan-viewer base), before I4 made every walk a loop.
 * computeLayout and shiftSubtree are copied VERBATIM; getDescendants is copied VERBATIM from the collapse handler and
 * wrapped in getDescendantsOf(rootId, childMap) because it closed over the handler's childMap. The four constants are
 * the base values. Never edit this file to match a new layout: it is the reference the loop must equal.
 */
'use strict';

    const NODE_W = 144;   // node box width
    const NODE_H = 70;    // node box height
    const H_GAP  = 72;    // horizontal gap between tree depth levels
    const V_GAP  = 14;    // vertical gap between sibling subtrees

    function computeLayout(nodeId, childMap, positions, depth) {
        const kids = childMap[nodeId] || [];

        if (kids.length === 0) {
            positions[nodeId] = { x: depth * (NODE_W + H_GAP), y: 0 };
            return NODE_H;
        }

        // Layout each child subtree independently (each starts at y=0)
        const childHeights = kids.map(cid => computeLayout(cid, childMap, positions, depth + 1));

        // Stack children vertically
        let yOff = 0;
        kids.forEach((cid, i) => {
            shiftSubtree(cid, childMap, positions, 0, yOff);
            yOff += childHeights[i];
            if (i < kids.length - 1) yOff += V_GAP;
        });

        // Centre this node on the midpoint between first and last child centres
        const fy = positions[kids[0]].y + NODE_H / 2;
        const ly = positions[kids[kids.length - 1]].y + NODE_H / 2;
        const ny = (fy + ly) / 2 - NODE_H / 2;

        positions[nodeId] = { x: depth * (NODE_W + H_GAP), y: ny };
        return Math.max(NODE_H, yOff);
    }

    function shiftSubtree(nodeId, childMap, positions, dx, dy) {
        const p = positions[nodeId];
        if (p) { p.x += dx; p.y += dy; }
        (childMap[nodeId] || []).forEach(cid => shiftSubtree(cid, childMap, positions, dx, dy));
    }

    function getDescendantsOf(rootId, childMap) {
                    function getDescendants(nid) {
                        const kids = childMap[nid] || [];
                        let result = [...kids];
                        kids.forEach(k => { result = result.concat(getDescendants(k)); });
                        return result;
                    }
                    return getDescendants(rootId);
    }

module.exports = { computeLayout: computeLayout, shiftSubtree: shiftSubtree, getDescendantsOf: getDescendantsOf, NODE_W: NODE_W, NODE_H: NODE_H, H_GAP: H_GAP, V_GAP: V_GAP };
