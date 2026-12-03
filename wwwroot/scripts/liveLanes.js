// In the name of God, the Merciful, the Compassionate
// The live timeline's lanes (lane live-sessions-timeline-lanes, step 2b; brief section 4.2, critic ruling F12, render
// ruling V2). Imported as a module by Pages/SessionsTimeline.razor, like pageVisibility.js; not listed in index.html.
// Click position only: no mousemove and no hover listener. A click on a lane sends the fraction of the plot's width
// it landed at (0 to 1) to the page's [JSInvokable] OnLanesClick; a click on a blocking mark is the page's own.

export function watchClicks(host, dotnet) {
    const onClick = (e) => {
        const target = e.target;
        if (!target || typeof target.closest !== 'function') return;
        if (target.closest('.live-lane-mark')) return;
        const plot = target.closest('.live-lane-plot');
        if (!plot) return;
        const r = plot.getBoundingClientRect();
        if (!(r.width > 0)) return;
        const f = (e.clientX - r.left) / r.width;
        if (!Number.isFinite(f)) return;
        dotnet.invokeMethodAsync('OnLanesClick', f);
    };
    host.addEventListener('click', onClick);
    return { dispose: () => host.removeEventListener('click', onClick) };
}

// an invariant-culture number from LiveLaneGeometry), set here so the razor carries no style attribute.
export function layoutAxis(host) {
    if (!host || typeof host.querySelectorAll !== 'function') return;
    host.querySelectorAll('.live-axis-label').forEach((label) => {
        const f = parseFloat(label.dataset.frac);
        if (Number.isFinite(f)) label.style.left = (f * 100) + '%';
    });
}

// the core count's fraction of the lane height (data-frac, an invariant-culture number from LiveLaneGeometry), set here
// as style.bottom so the razor carries no style attribute.
export function layoutYAxis(host) {
    if (!host || typeof host.querySelectorAll !== 'function') return;
    host.querySelectorAll('.live-lane-core-label').forEach((label) => {
        const f = parseFloat(label.dataset.frac);
        if (Number.isFinite(f)) label.style.bottom = (f * 100) + '%';
    });
}
