/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// M3 stage 3a (lane bundle-licence-seats): the licence REQUEST file (schema sqltriage-licence-request-v1) the card's
/// LicenceRequestPanel downloads. The sample fixture Fixtures/licence-request-v1-sample.json is held in step HERE (the
/// builder must produce it, field for field and in order, from the same inputs) and is copied into the corpus as
/// tools/CorpusEncryptor.Tests/Fixtures/licence-request-v1-sample.json, which corpus SignLeaseCoveredFileTests feeds to
/// `sign-lease --covered-file` (the request round-trips into a v2 lease).
/// </summary>
public sealed class LicenceRequestFileTests
{
    private static readonly DateTime Created = new(2026, 10, 27, 8, 0, 0, DateTimeKind.Utc);
    private static readonly string FpNew = BundleFixtureFactory.FingerprintOf("harness-new2022");
    private static readonly string FpOld = BundleFixtureFactory.FingerprintOf("harness-old2017");

    private static string SamplePath => Path.Combine(RawPassedScan.RepoRoot().FullName,
        "Tests", "SQLTriage.Tests", "Licensing", "Fixtures", "licence-request-v1-sample.json");

    private static string Compact(string json) => JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void The_builder_writes_the_committed_sample_field_for_field()
    {
        var built = LicenceRequestFile.Build("Harness Test Co", "harness.test", "HARNESS-HOST-01", Created, "0.99.4.5024", new[]
        {
            new LicenceRequestInstance("OLD2017", FpOld),
            new LicenceRequestInstance("NEW2022", FpNew),
            new LicenceRequestInstance("NEW2022 alias", FpNew.ToUpperInvariant()),   // one instance under two names: one entry
        });
        Assert.Equal(Compact(File.ReadAllText(SamplePath)), Compact(built));
    }

    [Fact]
    public void The_sample_names_two_sorted_instances_and_the_schema()
    {
        var root = JsonDocument.Parse(File.ReadAllText(SamplePath)).RootElement;
        Assert.Equal(LicenceRequestFile.Schema, root.GetProperty("schema").GetString());
        var fps = root.GetProperty("instances").EnumerateArray().Select(i => i.GetProperty("fingerprint").GetString()!).ToArray();
        Assert.Equal(fps.OrderBy(f => f, StringComparer.Ordinal).ToArray(), fps);
        Assert.All(fps, f => Assert.True(LicenceRequestFile.IsFingerprint(f), f));
        Assert.Equal(new[] { "schema", "company", "adDomain", "installHost", "createdUtc", "appBuild", "instances" },
            root.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public void A_request_that_cannot_be_valid_is_refused_with_the_copy()
    {
        var one = new[] { new LicenceRequestInstance("A", FpNew) };
        Assert.Equal(LicenceRequestCopy.CompanyNeeded,
            Assert.Throws<ArgumentException>(() => LicenceRequestFile.Build(" ", "", "H", Created, "1", one)).Message);
        Assert.Equal(LicenceRequestCopy.NothingTicked,
            Assert.Throws<ArgumentException>(() => LicenceRequestFile.Build("Co", "", "H", Created, "1", Array.Empty<LicenceRequestInstance>())).Message);
        Assert.Equal(LicenceRequestCopy.BadFingerprint("A"),
            Assert.Throws<ArgumentException>(() => LicenceRequestFile.Build("Co", "", "H", Created, "1", new[] { new LicenceRequestInstance("A", "abc") })).Message);
        var many = Enumerable.Range(0, 501).Select(i => new LicenceRequestInstance("L" + i, BundleFixtureFactory.FingerprintOf("m" + i)));
        Assert.Equal(LicenceRequestCopy.TooMany(500),
            Assert.Throws<ArgumentException>(() => LicenceRequestFile.Build("Co", "", "H", Created, "1", many)).Message);

        // The card asks the same rule BEFORE building (it never reads an exception's text): same words, null when valid.
        Assert.Equal(LicenceRequestCopy.CompanyNeeded, LicenceRequestFile.Refusal(" ", one));
        Assert.Equal(LicenceRequestCopy.NothingTicked, LicenceRequestFile.Refusal("Co", Array.Empty<LicenceRequestInstance>()));
        Assert.Equal(LicenceRequestCopy.BadFingerprint("A"), LicenceRequestFile.Refusal("Co", new[] { new LicenceRequestInstance("A", "abc") }));
        Assert.Equal(LicenceRequestCopy.TooMany(500), LicenceRequestFile.Refusal("Co", many));
        Assert.Null(LicenceRequestFile.Refusal("Co", one));
    }

    [Fact]
    public void The_file_name_is_safe_and_dated()
    {
        Assert.Equal("sqltriage-licence-request-HOST-01-20261027-080000.json", LicenceRequestFile.FileName("HOST-01", Created));
        Assert.Equal("sqltriage-licence-request-host-20261027-080000.json", LicenceRequestFile.FileName("..\\/:", Created));
    }

    /// <summary>
    /// R5/Q3: every operator-facing string of the request lives in LicenceRequestCopy. ⚠ A TRIPWIRE ON CHARACTERS, not a
    /// parse: it reads the panel's source text and fails if any LicenceRequestCopy value is written there literally
    /// (a second copy that would drift), or if the panel stops reading a copy member it should show.
    /// </summary>
    [Fact]
    public void Every_request_string_lives_in_LicenceRequestCopy()
    {
        var panel = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Components", "Shared", "LicenceRequestPanel.razor"));
        var constants = typeof(LicenceRequestCopy).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).ToList();
        Assert.True(constants.Count >= 8, "liveness: LicenceRequestCopy's constants were not found");
        foreach (var f in constants)
        {
            var value = (string)f.GetRawConstantValue()!;
            Assert.DoesNotContain(value, panel, StringComparison.Ordinal);
        }
        foreach (var name in new[] { "Heading", "Help", "CompanyLabel", "Button", "IdentifyButton", "Downloaded", "Failed", "NotIdentified", "Working" })
            Assert.Contains("LicenceRequestCopy." + name, panel, StringComparison.Ordinal);
    }
}
