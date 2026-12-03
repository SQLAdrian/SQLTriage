/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing.Crypto;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// INV-U5a-2b: the check catalogue carries no fix text unless FixSteps is allowed, whatever the bundle
/// carries (today's free bundle is unredacted). Both catalogue loads in CheckRepositoryService strip;
/// the bundle path is exercised here end to end. CheckRepositoryService.AddCheck has no product caller;
/// a caller added later must strip too.
/// </summary>
public sealed class CatalogueFixStripTests
{
    private const string CheckMd = @"---
id: SQLT-CORE-00042
title: Strip Test Check
category: Performance
severity: Medium
source:
  framework: sp_Blitz
  ref: 42
applicability:
  engine_editions: [SqlServer]
  scope: instance
result_contract: verdict
framework_mappings: []
provenance: custom
remediation:
  auto_fixable: false
  risk_class: standard
  method: tsql
  cmdlet_or_template: EXEC dbo.fix_check_42
---

## Intent
A strip test check.

## Remediation
Run the fix script for check 42.

## ELI5 Remediation
Turn it off and on again.
";

    private static BundleManifest Manifest(string tier, bool demo = false)
    {
        var m = EditionBundles.Manifest(tier, demo: demo);
        m.Corpus["check_042_strip.yaml"] = CheckMd;
        m.Corpus["check_042_strip.sql"] = "SELECT 0 AS Result";
        return m;
    }

    private static async Task<CheckRepositoryService> LoadAsync(BundleAccessor accessor)
    {
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration: null, bundle: accessor);
        await repo.LoadChecksAsync();
        Assert.Null(repo.LoadError);
        return repo;
    }

    [Fact]
    public async Task Free_catalogue_carries_no_fix_text_even_with_an_unredacted_bundle()
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Free"), Tier.Free));
        var repo = await LoadAsync(a);

        var c = Assert.Single(repo.Checks);
        Assert.Null(c.RecommendedAction);
        Assert.Null(c.Eli5Remediation);
        // Vacuous by construction: SqlCheckBuilder never sets DetailedRemediation. Kept so a parser that
        // starts setting it is covered from day one.
        Assert.Null(c.DetailedRemediation);
        Assert.Null(c.Remediation);   // the fixture carries a remediation block (see Full_catalogue_keeps_fix_text)
    }

    [Fact]
    public async Task Demo_catalogue_carries_no_fix_text()
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Full", demo: true), Tier.Full));
        var repo = await LoadAsync(a);
        Assert.Null(Assert.Single(repo.Checks).RecommendedAction);
    }

    [Fact]
    public async Task Full_catalogue_keeps_fix_text()
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Full"), Tier.Full));
        var repo = await LoadAsync(a);

        var c = Assert.Single(repo.Checks);
        Assert.Contains("fix script for check 42", c.RecommendedAction);
        Assert.Contains("Turn it off", c.Eli5Remediation);
        Assert.Contains("fix_check_42", c.Remediation?.CmdletOrTemplate);   // positive control for the block
    }

    [Fact]
    public async Task Licence_lapse_strips_the_text_again()
    {
        // The lapse direction (Full to Free) through the same BundleStateChanged reload.
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Full"), Tier.Full));
        var repo = await LoadAsync(a);
        Assert.NotNull(Assert.Single(repo.Checks).RecommendedAction);

        a.Replace(VerifiedBundle.ForTests(Manifest("Free"), Tier.Free));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && repo.Checks.FirstOrDefault()?.RecommendedAction is not null)
            await Task.Delay(50);

        var c = Assert.Single(repo.Checks);
        Assert.Null(c.RecommendedAction);
        Assert.Null(c.Eli5Remediation);
        Assert.Null(c.Remediation);
    }

    // The source-parser load (a Debug-only path in the product; internal and reachable here) strips too.
    private static async Task<CheckRepositoryService> LoadFromSourceAsync(BundleAccessor accessor, string dir)
    {
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration: null, bundle: accessor);
        await repo.LoadFromSourceDirectoryAsync(dir);
        Assert.Null(repo.LoadError);
        Assert.Equal("source-parser", repo.LoadSource);
        return repo;
    }

    [Fact]
    public async Task Source_parser_load_strips_too()
    {
        var dir = Path.Combine(Path.GetTempPath(), "u5a-strip-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "check.md"), CheckMd + "\n## Query\n```sql\nSELECT 0 AS Result\n```\n");

            var free = new BundleAccessor();
            free.Replace(VerifiedBundle.ForTests(Manifest("Free"), Tier.Free));
            var c = Assert.Single((await LoadFromSourceAsync(free, dir)).Checks);
            Assert.Null(c.RecommendedAction);
            Assert.Null(c.Eli5Remediation);
            Assert.Null(c.Remediation);

            // Positive control: the same directory under Full keeps the text, so the fixture is not empty.
            var full = new BundleAccessor();
            full.Replace(VerifiedBundle.ForTests(Manifest("Full"), Tier.Full));
            Assert.Contains("fix script for check 42", Assert.Single((await LoadFromSourceAsync(full, dir)).Checks).RecommendedAction);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup */ } }
    }

    [Fact]
    public async Task Licence_change_restores_text()
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Free"), Tier.Free));
        var repo = await LoadAsync(a);
        Assert.Null(Assert.Single(repo.Checks).RecommendedAction);

        // The constructor's BundleStateChanged subscription reloads the catalogue asynchronously.
        a.Replace(VerifiedBundle.ForTests(Manifest("Full"), Tier.Full));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && repo.Checks.FirstOrDefault()?.RecommendedAction is null)
            await Task.Delay(50);

        Assert.Contains("fix script for check 42", Assert.Single(repo.Checks).RecommendedAction);
    }
}

/// <summary>
/// INV-U5a-3: FixStepsPresenter withholds OUR fix text by licence state and origin, never by blank text,
/// and never withholds third-party text.
/// </summary>
public sealed class FixStepsPresenterTests
{
    private sealed class Ent : IContentEntitlements
    {
        private readonly bool _fix;
        public Ent(bool fix) { _fix = fix; }
        public bool Has(ContentKind kind) => kind == ContentKind.FixSteps ? _fix : false;
        public FullTierState State => _fix ? FullTierState.Available : FullTierState.FreeTier;
        public event EventHandler? Changed { add { } remove { } }
    }

    [Fact]
    public void Withheld_only_for_our_checks()
    {
        var free = new Ent(false);
        var full = new Ent(true);

        // SQLT- id + null text + free => withheld with the notice.
        var a = FixStepsPresenter.For(null, "SQLT-CORE-00001", free);
        Assert.True(a.Withheld);
        Assert.Null(a.Text);
        Assert.Equal(EditionCopy.For(ContentKind.FixSteps), a.Notice);

        // SQLT- id + NON-empty text (an old persisted result) + free => withheld, text dropped.
        var b = FixStepsPresenter.For("DROP the thing", "SQLT-CORE-00001", free);
        Assert.True(b.Withheld);
        Assert.Null(b.Text);

        // Null entitlements => withheld for SQLT-, no throw.
        Assert.True(FixStepsPresenter.For("x", "SQLT-CORE-00001", null).Withheld);

        // Third-party id => never withheld.
        var va = FixStepsPresenter.For(null, "VA1234", free);
        Assert.False(va.Withheld);
        Assert.Equal("", FixStepsPresenter.TextOrNotice(null, "VA1234", free));
        Assert.Equal("ms text", FixStepsPresenter.TextOrNotice("ms text", "VA1234", null));

        // Entitled + null => not withheld (genuinely absent).
        var e = FixStepsPresenter.For(null, "SQLT-CORE-00001", full);
        Assert.False(e.Withheld);
        Assert.Null(e.Text);
        Assert.Equal("", FixStepsPresenter.TextOrNotice(null, "SQLT-CORE-00001", full));

        // Entitled + text => the text.
        Assert.Equal("fix", FixStepsPresenter.TextOrNotice("fix", "SQLT-CORE-00001", full));
        // Free + text => the notice, never the text.
        Assert.Equal(EditionCopy.For(ContentKind.FixSteps), FixStepsPresenter.TextOrNotice("fix", "SQLT-CORE-00001", free));
    }

    [Fact]
    public void IsOurs_is_the_SQLT_prefix_ordinal()
    {
        Assert.True(FixStepsPresenter.IsOurs("SQLT-X"));
        Assert.False(FixStepsPresenter.IsOurs("sqlt-x"));
        Assert.False(FixStepsPresenter.IsOurs(null));
        Assert.False(FixStepsPresenter.IsOurs("CHK-100"));
    }
}

// CommunityCapTransitionTests (E11, the community read-only window's persistence) is deleted with the window
// (lane bundle-community-public-download A7).
