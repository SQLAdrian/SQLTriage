// In the name of God, the Merciful, the Compassionate
using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The alert-flood mute notice (lane alert-flood-toast-in-the-way, 2026-10-12). Adrian: "notifications box cannot
/// be hidden and sits a bit in the way". The notice moved from the fixed toast stack (top:70px, right:20px, over every
/// page's own toolbar) into MainLayout's in-flow .page-notices, with a per-window Hide keyed to the flood.
/// Rendered through the house static HtmlRenderer (there is no bUnit), so a click cannot be dispatched here: the
/// Hide handler's shape is pinned by PagesSinglePageHonestyTests.The_mute_notice_hide_is_local_and_never_unmutes.
/// </summary>
public class AlertMuteNoticeTests
{
    private static async Task<string> Render(ToastService toast)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(toast);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<AlertMuteNotice>()).ToHtmlString());
    }

    [Fact]
    public async Task A_muted_service_renders_the_notice_as_an_in_flow_bar_with_a_hide_control()
    {
        var toast = new ToastService();
        toast.MuteFor(5);
        toast.ShowAlert("Disk full", "critical", critical: true);
        toast.ShowAlert("Log full", "critical", critical: true);

        var html = await Render(toast);

        html.Should().Contain("page-notice-bar--alert-mute");
        html.Should().Contain("Alert toasts muted.");
        html.Should().Contain("2 alerts have been withheld so far.");
        html.Should().Contain("page-notice-bar-dismiss", "the notice must be hideable (2026-10-12)");
        html.Should().NotContain("alert-mute-chip", "a new window starts with the full notice, not the chip");
    }

    [Fact]
    public async Task An_unmuted_service_renders_nothing()
    {
        var html = await Render(new ToastService());
        html.Trim().Should().BeEmpty();
    }

    [Fact]
    public void The_toast_stack_is_anchored_away_from_the_page_toolbars()
    {
        // Tripwire on the CSS text, not a layout measurement: the live geometry is the gate's job.
        var css = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot/css/app.css"));
        var m = System.Text.RegularExpressions.Regex.Match(css, @"\n\.toast-container\s*\{(?<b>[^}]*)\}");
        m.Success.Should().BeTrue();
        var body = m.Groups["b"].Value.Replace(" ", "");
        body.Should().Contain("bottom:44px", "above the 30px status bar, whose controls a toast must not cover");
        body.Should().NotContain("top:");
    }

    [Fact]
    public void The_toast_stack_is_capped_so_a_flood_cannot_climb_over_the_page()
    {
        // Tripwire on the source text. Gate 2026-10-12: five stacked flood toasts reached y=379 at 1280x800.
        var src = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Components/Shared/ToastContainer.razor"));
        src.Should().Contain("private const int MaxVisibleToasts = 3;");
        src.Should().Contain(".SkipLast(MaxVisibleToasts)");
    }
}
