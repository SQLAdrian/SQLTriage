/* In the name of God, the Merciful, the Compassionate */

// Lane live-session-sampler, render ruling R1 (2026-11-21; meta evidence/live-sessions-timeline-2026-11-19/
// BRIEF-step2a-live-session-sampler.md, "Render rulings"). INVARIANT: when the desktop window is minimised or hidden, the
// page inside it reads document.visibilityState "hidden" and fires visibilitychange; when it is shown again, "visible".
// The render proof found a minimised window kept the page "visible", so the live sessions sampler kept reading the server.
// Cause BELIEVED (read, not run): the WPF WebView2 control sets its controller's IsVisible from the element's own WPF
// IsVisible, and a minimised window keeps its elements' IsVisible true. So MainWindow.ApplyWebViewVisibility hides the
// WebView's host whenever this rule says the window is not shown.

using System.Windows;

namespace SQLTriage
{
    /// <summary>When the desktop window's WebView is shown (render ruling R1, rows D1 to D5).</summary>
    internal static class DesktopWebViewVisibility
    {
        /// <summary>
        /// Shown only when the window is visible and not minimised (rows D1 to D5). MainWindow.ApplyWebViewVisibility applies
        /// it from OnStateChanged and from its IsVisibleChanged handler. Tests:
        /// DesktopWebViewVisibilityTests.D1_D5_the_webview_is_shown_only_when_the_window_is_visible_and_not_minimised and
        /// DesktopWebViewVisibilityTests.MainWindow_applies_the_visibility_on_a_state_change_and_on_a_visibility_change
        /// (a tripwire over MainWindow.xaml.cs).
        /// </summary>
        internal static bool Shown(WindowState state, bool windowIsVisible) => windowIsVisible && state != WindowState.Minimized;
    }
}
