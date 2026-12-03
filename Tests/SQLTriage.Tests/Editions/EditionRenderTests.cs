/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>Renders a component through the house HtmlRenderer (the PainNowPanelRenderTests pattern).</summary>
internal static class EditionRender
{
    public static async Task<string> RenderAsync<T>(Action<IServiceCollection>? services = null,
        IDictionary<string, object?>? parameters = null) where T : IComponent
    {
        var sc = new ServiceCollection();
        sc.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        services?.Invoke(sc);
        await using var provider = sc.BuildServiceProvider();
        var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
        await using var renderer = new HtmlRenderer(provider, loggerFactory);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var view = parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(parameters);
            var output = await renderer.RenderComponentAsync<T>(view);
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(html);
    }

    /// <summary>
    /// The publish language gate's patterns (scripts/verify-public-tree.ps1, $langPatterns), assembled at run
    /// time from fragments so this file itself trips no gate.
    /// </summary>
    public static IReadOnlyList<Regex> LanguageGate() => new[]
    {
        new Regex("prem" + "ium", RegexOptions.IgnoreCase),
        new Regex("lic" + "en[cs]" + "e", RegexOptions.IgnoreCase),
        new Regex(@"\bStr" + @"ipe\b|sk_" + "live_|pk_" + "live_"),
        new Regex("un" + "lock", RegexOptions.IgnoreCase),
        new Regex("up" + "sell", RegexOptions.IgnoreCase),
        new Regex("activ" + "ation", RegexOptions.IgnoreCase),
        new Regex("bip" + @"39|\bword" + @"list\b", RegexOptions.IgnoreCase),
        new Regex("lic" + "ense-issuer|lic" + "ence-issuer", RegexOptions.IgnoreCase),
        new Regex("NZ" + @"\$"),
        new Regex("pric" + "ing", RegexOptions.IgnoreCase),
        new Regex("consolidation" + "[ -]model", RegexOptions.IgnoreCase),
    };

    public static void AssertPassesGate(string text)
    {
        foreach (var r in LanguageGate())
            Assert.False(r.IsMatch(text), $"'{text}' matches the publish language gate pattern /{r}/");
    }
}

/// <summary>E4 + INV-U5a-7: one notice per paid kind, the copy from EditionCopy, and the copy passes the gate.</summary>
public sealed class EditionNoticeRenderTests
{
    public static IEnumerable<object[]> Kinds() =>
        Enum.GetValues<ContentKind>().Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task One_copy_per_kind(ContentKind kind)
    {
        var html = await EditionRender.RenderAsync<EditionNotice>(parameters: new Dictionary<string, object?> { ["Kind"] = kind });
        Assert.Contains(EditionCopy.For(kind), html);
        Assert.Contains($"href=\"{EditionCopy.WhatFullAuditAddsUrl}\"", html);
        Assert.Contains(EditionCopy.WhatFullAuditAddsText, html);
        Assert.Contains("rel=\"noopener\"", html);
        Assert.Contains("role=\"note\"", html);
    }

    [Fact]
    public async Task Inline_adds_the_inline_class()
    {
        var html = await EditionRender.RenderAsync<EditionNotice>(parameters: new Dictionary<string, object?>
        {
            ["Kind"] = ContentKind.FixSteps, ["Inline"] = true,
        });
        Assert.Contains("edition-notice--inline", html);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Every_kind_has_copy(ContentKind kind)
    {
        var copy = EditionCopy.For(kind);
        Assert.False(string.IsNullOrWhiteSpace(copy));
        Assert.EndsWith("part of Full Audit.", copy);
        EditionRender.AssertPassesGate(copy);
    }

    [Fact]
    public async Task Copy_passes_the_language_gate()
    {
        var all = new List<string>
        {
            EditionCopy.WhatFullAuditAddsText,
            EditionCopy.WhatFullAuditAddsUrl,
            // The instance-cap sentences are deleted with the cap (lane bundle-community-public-download A7).
        };
        all.AddRange(Enum.GetValues<ContentKind>().Select(EditionCopy.For));
        foreach (var kind in Enum.GetValues<ContentKind>())
            all.Add(await EditionRender.RenderAsync<EditionNotice>(parameters: new Dictionary<string, object?> { ["Kind"] = kind }));
        foreach (var s in all) EditionRender.AssertPassesGate(s);
        // The 06-12 rule: the copy never asks for payment.
        foreach (var s in all) Assert.DoesNotMatch(new Regex(@"\b(buy|purchase|pay|upgrade now)\b", RegexOptions.IgnoreCase), s);
    }
}

/// <summary>CX6: why it matters, its sources and the controls it maps to; each section only with data.</summary>
public sealed class FindingProvenanceRenderTests
{
    [Fact]
    public async Task Renders_why_source_and_maps()
    {
        var maps = Enumerable.Range(1, 14)
            .Select(i => new SQLTriage.Data.Parser.FrameworkMapping("CIS", $"2.{i}", null, null, new Dictionary<string, string>()))
            .ToList();
        var html = await EditionRender.RenderAsync<FindingProvenance>(parameters: new Dictionary<string, object?>
        {
            ["Check"] = new SqlCheck { Id = "SQLT-X", Sources = new List<string> { "https://learn.microsoft.com/x", "Brent Ozar sp_Blitz" } },
            ["Maps"] = maps,
            ["BusinessImpact"] = "Backups are **missing**.",
        });
        Assert.Contains("Why it matters:", html);
        Assert.Contains("<strong>missing</strong>", html);
        Assert.Contains("Source:", html);
        Assert.Contains("href=\"https://learn.microsoft.com/x\"", html);
        Assert.Contains("rel=\"noopener\"", html);
        Assert.Contains("Brent Ozar sp_Blitz", html);
        Assert.Contains("Maps to:", html);
        Assert.Contains("CIS 2.1, CIS 2.2", html);
        Assert.Contains("CIS 2.12 and 2 more", html);
        Assert.DoesNotContain("CIS 2.13", html);
    }

    [Fact]
    public async Task Renders_nothing_without_data()
    {
        var html = await EditionRender.RenderAsync<FindingProvenance>(parameters: new Dictionary<string, object?>
        {
            ["Check"] = new SqlCheck { Id = "SQLT-X" },
            ["Maps"] = null,
            ["BusinessImpact"] = " ",
        });
        Assert.DoesNotContain("Why it matters", html);
        Assert.DoesNotContain("Source:", html);
        Assert.DoesNotContain("Maps to:", html);
    }
}

// InstanceCapNoticeRenderTests (E16) is deleted with InstanceCapNotice (lane bundle-community-public-download A7).
