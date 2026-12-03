/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Cli;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Cli;

/// <summary>
/// Lane bundle-licence-hardening M3: the release check opens a free-bundle.dat with the PRODUCTION key set (keys = null)
/// at this app's generation, and says why when it does not. The production private key is never needed: a file the test
/// key signed is a FOREIGN key to the production set, which is exactly the case the ship scripts must stop.
/// </summary>
public sealed class VerifyFreeBundleCommandTests
{
    private static byte[] Frame(int? generation = null) => generation is { } g
        ? FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest(), generation: g)
        : FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest());

    private static (int Exit, string Out, string Err) Run(byte[] file, bool testKeys)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = VerifyFreeBundleCommand.Verify(file, testKeys ? BundleFixtureFactory.TestSigningKeys : null, o, e);
        return (exit, o.ToString(), e.ToString());
    }

    [Fact]
    public void Unsigned_free_bundle_is_refused()
    {
        var (exit, _, err) = Run(Frame(), testKeys: false);
        Assert.Equal(3, exit);
        Assert.Contains("refused-Unsigned", err, StringComparison.Ordinal);
        Assert.Contains(BundleRefusalWording.Because(BundleEnvelopeRefusal.Unsigned), err, StringComparison.Ordinal);
    }

    [Fact]
    public void Foreign_key_free_bundle_is_refused_by_the_production_set()
    {
        var (exit, outText, err) = Run(BundleFixtureFactory.SignFree(Frame()), testKeys: false);
        Assert.Equal(3, exit);
        Assert.Contains("refused-UnknownKey", err, StringComparison.Ordinal);
        Assert.DoesNotContain("OK", outText, StringComparison.Ordinal);
    }

    [Fact]
    public void Full_kind_file_is_refused()
    {
        var (exit, _, err) = Run(BundleFixtureFactory.SignFull(Frame()), testKeys: true);
        Assert.Equal(3, exit);
        Assert.Contains("refused-KindNotAllowed", err, StringComparison.Ordinal);
    }

    [Fact]
    public void Signed_free_bundle_at_this_generation_opens()
    {
        var (exit, outText, err) = Run(BundleFixtureFactory.SignFree(Frame()), testKeys: true);
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, err);
        Assert.Contains("free-bundle OK", outText, StringComparison.Ordinal);
        Assert.Contains($"generation {FreeBundleCodec.Generation}", outText, StringComparison.Ordinal);
    }

    [Fact]
    public void Signed_free_bundle_at_another_generation_is_refused()
    {
        var (exit, _, err) = Run(BundleFixtureFactory.SignFree(Frame(FreeBundleCodec.Generation - 1)), testKeys: true);
        Assert.Equal(4, exit);
        Assert.Contains($"generation {FreeBundleCodec.Generation}", err, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_file_is_a_usage_error()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var path = Path.Combine(Path.GetTempPath(), "sqlt-vfb-" + Guid.NewGuid().ToString("N"), "free-bundle.dat");
        Assert.Equal(2, VerifyFreeBundleCommand.VerifyFile(path, null, o, e));
        Assert.Contains("cannot read", e.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Fix round 1 (gate finding F1): the verb "reads one file, writes nothing", so Program.Main must dispatch it BEFORE the
    /// config\, docs\ and BPScripts\ seeders, which create files beside the exe on a first run. Reads Program.cs with
    /// line comments stripped, so this is a SOURCE tripwire (a character scan, not a syntax tree); the live proof is running the
    /// built exe with the verb in a folder holding no config\ and listing the folder afterwards.
    /// </summary>
    [Fact]
    public void Verb_is_dispatched_before_the_config_seeders()
    {
        var text = File.ReadAllText(Path.Combine(SQLTriage.Tests.FrkContractTests.RepoRoot(), "Program.cs"));
        var code = string.Join("\n", text.Split('\n').Select(l =>
        {
            var i = l.IndexOf("//", StringComparison.Ordinal);
            return i >= 0 ? l[..i] : l;
        }));
        var main = Regex.Match(code, @"public\s+static\s+void\s+Main\s*\([^)]*\)(?<body>.*)", RegexOptions.Singleline).Groups["body"].Value;
        Assert.False(string.IsNullOrEmpty(main), "Program.Main must still be the entry point");

        var verb = main.IndexOf("VerifyFreeBundleCommand.Run(", StringComparison.Ordinal);
        Assert.True(verb > -1, "Program.Main must dispatch the --verify-free-bundle verb");
        foreach (var seeder in new[] { "ConfigDefaultsSeeder.Run()", "ConfigDefaultsSeeder.RunDocs()", "ConfigDefaultsSeeder.RunBPScripts()" })
        {
            var at = main.IndexOf(seeder, StringComparison.Ordinal);
            Assert.True(at > -1, $"Program.Main must still call {seeder}");
            Assert.True(verb < at, $"the verb must be dispatched before {seeder}: it writes nothing, the seeders do");
        }
    }

    /// <summary>The twin (lane collector-cadence-and-report, CC7): --collection-report writes nothing but its --out file, so it
    /// too is dispatched before the seeders, which create config\, docs\ and BPScripts\ beside the exe. It is dispatched
    /// before --verify-free-bundle as well, so the two together reach its own refusal (row R3).</summary>
    [Fact]
    public void Collection_report_is_dispatched_before_the_config_seeders()
    {
        var text = File.ReadAllText(Path.Combine(SQLTriage.Tests.FrkContractTests.RepoRoot(), "Program.cs"));
        var code = string.Join("\n", text.Split('\n').Select(l =>
        {
            var i = l.IndexOf("//", StringComparison.Ordinal);
            return i >= 0 ? l[..i] : l;
        }));
        var main = Regex.Match(code, @"public\s+static\s+void\s+Main\s*\([^)]*\)(?<body>.*)", RegexOptions.Singleline).Groups["body"].Value;
        Assert.False(string.IsNullOrEmpty(main), "Program.Main must still be the entry point");

        var verb = main.IndexOf("CollectionReportCommand.Run(", StringComparison.Ordinal);
        Assert.True(verb > -1, "Program.Main must dispatch the --collection-report verb");
        Assert.True(verb < main.IndexOf("VerifyFreeBundleCommand.Run(", StringComparison.Ordinal),
            "the collection report is dispatched before --verify-free-bundle, so the two together are refused by its own check");
        foreach (var seeder in new[] { "ConfigDefaultsSeeder.Run()", "ConfigDefaultsSeeder.RunDocs()", "ConfigDefaultsSeeder.RunBPScripts()" })
        {
            var at = main.IndexOf(seeder, StringComparison.Ordinal);
            Assert.True(at > -1, $"Program.Main must still call {seeder}");
            Assert.True(verb < at, $"the verb must be dispatched before {seeder}: it writes nothing but its file, the seeders do");
        }
    }
}
