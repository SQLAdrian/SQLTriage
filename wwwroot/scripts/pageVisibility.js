/* In the name of God, the Merciful, the Compassionate */

// Lane live-session-sampler (step 2a of the Live Sessions timeline, 2026-11-20). Tells a page whether its tab can be seen,
// so the shared live sessions sampler runs no query for a tab nobody can see (invariant S1; Adrian's answer "Pause when
// hidden or idle"). Loaded as a module by Pages/SessionsTimeline.razor; a visibilitychange listener that calls the page's
// [JSInvokable] OnVisibilityChanged. Returns a handle whose dispose() removes the listener.
export function watch(dotNetRef) {
    var report = function () {
        dotNetRef.invokeMethodAsync('OnVisibilityChanged', document.visibilityState === 'visible').catch(function () { });
    };
    document.addEventListener('visibilitychange', report);
    report();
    return {
        dispose: function () { document.removeEventListener('visibilitychange', report); }
    };
}
