/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-session-sampler, render ruling R1 (meta evidence/live-sessions-timeline-2026-11-19/
/// BRIEF-step2a-live-session-sampler.md, "Render rulings"): when the desktop window is minimised or hidden, the page
/// inside it reads document.visibilityState "hidden". The rule is <see cref="DesktopWebViewVisibility.Shown"/> (rows D1
/// to D5); MainWindow applies it on a state change and on a visibility change (the tripwire below). The live proof is the
/// orchestrator's render after the landing, not this class.
/// </summary>
public sealed class DesktopWebViewVisibilityTests
{
    [Theory]
    [InlineData(WindowState.Normal, true, true)]        // D1
    [InlineData(WindowState.Maximized, true, true)]     // D2
    [InlineData(WindowState.Minimized, true, false)]    // D3
    [InlineData(WindowState.Normal, false, false)]      // D4: Hide to Tray
    [InlineData(WindowState.Minimized, false, false)]   // D5
    public void D1_D5_the_webview_is_shown_only_when_the_window_is_visible_and_not_minimised(WindowState state, bool windowIsVisible, bool shown)
        => Assert.Equal(shown, DesktopWebViewVisibility.Shown(state, windowIsVisible));

    [Fact]
    public void MainWindow_applies_the_visibility_on_a_state_change_and_on_a_visibility_change()
    {
        // TRIPWIRE (characters over MainWindow.xaml.cs), not the guarantee: it finds ApplyWebViewVisibility() called in
        // the body of OnStateChanged and in the body of the method attached to IsVisibleChanged. A call reached another
        // way, or a body this pattern misreads, can fool it.
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "MainWindow.xaml.cs"));
        Assert.Contains("StateChanged += OnStateChanged;", src, StringComparison.Ordinal);
        var handler = Regex.Match(src, @"\bIsVisibleChanged \+= (\w+);");
        Assert.True(handler.Success, "MainWindow attaches no handler to IsVisibleChanged");
        Assert.Contains("ApplyWebViewVisibility();", Body(src, "OnStateChanged"), StringComparison.Ordinal);
        Assert.Contains("ApplyWebViewVisibility();", Body(src, handler.Groups[1].Value), StringComparison.Ordinal);
    }

    /// <summary>The text between a MainWindow method's opening brace and its closing brace (eight spaces in).</summary>
    private static string Body(string src, string method)
    {
        var m = Regex.Match(src, @"private void " + Regex.Escape(method) + @"\([^)]*\)\s*\{(?<body>.*?)\r?\n        \}", RegexOptions.Singleline);
        Assert.True(m.Success, $"MainWindow.{method} was not found");
        return m.Groups["body"].Value;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
