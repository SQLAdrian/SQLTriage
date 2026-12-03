/* In the name of God, the Merciful, the Compassionate */

// ── The audit page's INCOMPLETE-READ banner and export message, RENDERED, 2026-10-19 ─────────────
//
// Lane audit-bundle-event-total. Pages/AuditLogViewer.razor loads its list through
// AuditLogService.ReadEntries; when a segment in the window could not be read, a banner from
// AuditEntriesRead.ListBannerText sits above the "No entries found", "total loaded" and empty-state
// texts, and the export status message carries AuditEntriesRead.ExportNoteText.
//
// WHAT IS REAL HERE. The REAL page through the real Blazor HtmlRenderer and DI graph, the harness of
// AuditProvenanceAndUnverifiableBannerRenderTests.RenderAuditPageAsync, role Admin. The segment is
// written by the production writer and held by a real FileShare.None handle while the page loads
// (the service is built FIRST: its constructor reads segments).
//
// WHAT IS NOT. HtmlRenderer is static, so the Export buttons cannot be clicked, and a click would
// write a file into the real user's Downloads folder. The export MESSAGE is pinned through the one
// private method both ExportCsv and ExportJson build it with (ExportedMessage), on the rendered page
// instance; the click path itself is not exercised.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class AuditLogViewerIncompleteReadRenderTests : IDisposable
{
    private readonly List<string> _dirs = new();

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "_sqlt_incomplete_read_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { /* a locked segment is not a test failure */ }
        }
    }

    /// <summary>Hosts the real page and captures its instance, so the export message can be read
    /// off the same component the renderer loaded.</summary>
    internal sealed class CapturingHost : ComponentBase
    {
        [Parameter] public Action<SQLTriage.Pages.AuditLogViewer>? Capture { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<SQLTriage.Pages.AuditLogViewer>(0);
            builder.AddComponentReferenceCapture(1, r => Capture?.Invoke((SQLTriage.Pages.AuditLogViewer)r));
            builder.CloseComponent();
        }
    }

    /// <summary>Same DI graph as AuditProvenanceAndUnverifiableBannerRenderTests.RenderAuditPageAsync,
    /// with the page hosted so its instance is captured.</summary>
    private static async Task<(string Html, SQLTriage.Pages.AuditLogViewer Page)> RenderAuditPageAsync(AuditLogService audit, string role)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        services.AddSingleton(audit);
        services.AddSingleton<HostEnvironmentInfo>();
        services.AddSingleton<RbacService>();
        services.AddScoped<AppUserState>();

        await using var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppUserState>().SetRole(role);

        var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, loggerFactory);

        SQLTriage.Pages.AuditLogViewer? page = null;
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(CapturingHost.Capture)] = (Action<SQLTriage.Pages.AuditLogViewer>)(p => page = p),
        });
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<CapturingHost>(parameters);
            return output.ToHtmlString();
        });
        Assert.NotNull(page);
        return (html, page!);
    }

    private static string VisibleText(string html)
        => System.Net.WebUtility.HtmlDecode(
            Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ").Trim());

    private static string ExportedMessage(SQLTriage.Pages.AuditLogViewer page, string format, int count, string fileName)
    {
        var method = typeof(SQLTriage.Pages.AuditLogViewer).GetMethod("ExportedMessage", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        return (string)method!.Invoke(page, new object[] { format, count, fileName })!;
    }

    private static bool ExportReadComplete(SQLTriage.Pages.AuditLogViewer page)
    {
        var prop = typeof(SQLTriage.Pages.AuditLogViewer).GetProperty("ExportReadComplete", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(prop);
        return (bool)prop!.GetValue(page)!;
    }

    private static (AuditLogService Audit, string Segment) SeededService(string dir)
    {
        var audit = new AuditLogService(dir, startFlushTimer: false);
        for (int i = 0; i < 3; i++) audit.LogConnectionAttempt($"srv{i}", success: true);
        audit.Flush();
        var segment = Directory.GetFiles(dir, "audit-*.jsonl")
                               .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Last();
        return (audit, segment);
    }

    private const string BannerLead = "This list may be incomplete.";

    [Fact]
    public async Task A_held_segment_shows_the_named_banner_above_the_counts_and_in_the_export_message()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (audit, segment) = SeededService(NewDir());
        using var _ = audit;
        var name = Path.GetFileName(segment);
        var incomplete = $"1 audit log file could not be read, so its events are not counted: {name} (it was locked by another open handle).";

        string html;
        SQLTriage.Pages.AuditLogViewer page;
        using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            (html, page) = await RenderAuditPageAsync(audit, AppRoles.Admin);

        var text = VisibleText(html);
        Assert.Contains($"{BannerLead} 1 audit log file could not be read: {name} (it was locked by another open handle). Its entries are not shown.",
            text, StringComparison.Ordinal);
        // Above the status bar: "No entries found" / "total loaded" never stand alone.
        Assert.True(text.IndexOf(BannerLead, StringComparison.Ordinal) < text.IndexOf("total loaded", StringComparison.Ordinal),
            "the incomplete-read banner must sit above the 'total loaded' count");

        Assert.Equal($"CSV exported (0 entries): AuditLog_x.csv This export may be incomplete. {incomplete}",
            ExportedMessage(page, "CSV", 0, "AuditLog_x.csv"));
        Assert.False(ExportReadComplete(page));
    }

    /// <summary>Lane bundle-audit-log-unread-segments (R3/C9, 2026-10-26): the page used to throw out of
    /// OnInitialized when the folder could not be listed (ReadEntries threw). The listing REALLY fails here:
    /// an ACL deny of ListDirectory for this account on the test's own folder (FolderListingDeny).</summary>
    [Fact]
    public async Task A_folder_that_cannot_be_listed_renders_the_folder_banner_instead_of_failing_the_page()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        var (audit, _) = SeededService(dir);
        using var svc = audit;
        var folder = Path.GetFileName(dir);

        string html;
        SQLTriage.Pages.AuditLogViewer page;
        using (new FolderListingDeny(dir))
            (html, page) = await RenderAuditPageAsync(audit, AppRoles.Admin);

        var text = VisibleText(html);
        Assert.Contains($"{BannerLead} The audit log folder could not be listed: {folder} (access was denied). " +
                        "Entries in files it could not list are not shown.", text, StringComparison.Ordinal);
        Assert.False(ExportReadComplete(page));
        Assert.Equal("CSV exported (0 entries): AuditLog_x.csv This export may be incomplete. The audit log folder could not be listed, " +
                     $"so events in files it could not list are not counted: {folder} (access was denied).",
            ExportedMessage(page, "CSV", 0, "AuditLog_x.csv"));
    }

    [Fact]
    public async Task A_complete_read_shows_no_banner_and_a_plain_export_message()
    {
        var (audit, _) = SeededService(NewDir());
        using var svc = audit;

        var (html, page) = await RenderAuditPageAsync(audit, AppRoles.Admin);

        Assert.DoesNotContain(BannerLead, VisibleText(html), StringComparison.Ordinal);
        Assert.Equal("JSON exported (3 entries): AuditLog_x.json", ExportedMessage(page, "JSON", 3, "AuditLog_x.json"));
        Assert.True(ExportReadComplete(page));
    }
}
