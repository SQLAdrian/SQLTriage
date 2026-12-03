/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using SQLTriage.Data.Parser;
using Xunit;

namespace SQLTriage.Tests.Parser;

/// <summary>
/// THE CROSS-REPO PARSE VECTOR (lane service-first-U5b, stage 3): a check the corpus tool has REDACTED for the free
/// bundle still parses in the app, through the production parse path, with no skip.
///
/// <para>The fixture <c>Parser/Fixtures/SQLT-TEST-00001.redacted.md</c> is a byte-identical copy of the corpus repo's
/// <c>tools/CorpusEncryptor.Tests/Fixtures/v2-expected/SQLT-TEST-00001.redacted.md</c> at corpus commit
/// <c>3ecba7079c27f1c8c749eae01aaaeec96ad1d14d</c>, git blob <c>613b2da08e0df0c24f779e878b54abb1167ef019</c>
/// (1,195 bytes, LF only). The ids live here, not in the fixture, because a comment in the fixture would change its
/// bytes. This test cannot reach the corpus repo in CI, so the copy's identity to the corpus is checked by the gate's
/// live step (the blob id of this fixture at HEAD against the corpus origin/master's blob id); this test asserts the
/// fixture still carries the recorded blob id.</para>
///
/// <para><b>WHY THE CRLF NORMALISATION.</b> Dev's <c>core.autocrlf</c> is true and <c>.gitattributes</c> names no
/// <c>Tests/</c> path, so a checkout on Windows may hold this file with CRLF line ends, while the bundle the corpus
/// tool writes carries the LF bytes. Parsing the checked-out bytes would prove a CRLF parse nobody ships, so every
/// <c>\r\n</c> becomes <c>\n</c> before the parse.</para>
/// </summary>
public sealed class RedactedCheckParsesTests
{
    private const string CorpusBlobId = "613b2da08e0df0c24f779e878b54abb1167ef019";

    private static string FixturePath() => Path.Combine(FrkContractTests.RepoRoot(),
        "Tests", "SQLTriage.Tests", "Parser", "Fixtures", "SQLT-TEST-00001.redacted.md");

    /// <summary>The fixture as the bundle carries it: the checked-out bytes with every CRLF turned into LF.</summary>
    private static byte[] NormalisedBytes()
    {
        var raw = File.ReadAllBytes(FixturePath());
        var text = Encoding.UTF8.GetString(raw).Replace("\r\n", "\n");
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>git's blob id: SHA-1 over "blob &lt;length&gt;", a NUL byte, then the bytes.</summary>
    private static string GitBlobId(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        var all = new byte[header.Length + bytes.Length];
        Buffer.BlockCopy(header, 0, all, 0, header.Length);
        Buffer.BlockCopy(bytes, 0, all, header.Length, bytes.Length);
        return Convert.ToHexString(SHA1.HashData(all)).ToLowerInvariant();
    }

    [Fact]
    public void Redacted_fixture_parses_without_skip()
    {
        var bytes = NormalisedBytes();
        var text = Encoding.UTF8.GetString(bytes);
        const string label = "Parser/Fixtures/SQLT-TEST-00001.redacted.md";

        SQLTriage.Data.Models.SqlCheck check;
        try
        {
            var mapping = SourceCatalogueLoader.ParseMappingFromText(text, label);
            check = SqlCheckBuilder.Build(mapping, label, null, new HashSet<string>(StringComparer.Ordinal)).Check;
        }
        catch (SourceParseException ex)
        {
            // SourceCatalogueLoader.Load catches exactly this exception and records the check as SKIPPED.
            throw new Xunit.Sdk.XunitException("the redacted check would be SKIPPED by the catalogue loader: " + ex.Message);
        }

        check.Id.Should().Be("SQLT-TEST-00001");
        check.RecommendedAction.Should().BeNull("the free redaction strips ## Remediation, so the free bundle carries no fix text");
        check.SqlQuery.Should().NotBeNullOrWhiteSpace("the ## Query block survives redaction and is what the app runs");
        check.EffortHours.Should().Be(1.5, "remediation_effort_hours: 1.5 survives redaction");
        check.IsBad.Should().BeTrue("bad: 3 parses as IsBad");

        // Identity last, so a parse failure above is reported as the parse failure it is.
        GitBlobId(bytes).Should().Be(CorpusBlobId,
            "the fixture must be the corpus tool's redacted output byte for byte (after CRLF normalisation). A different "
            + "id means the fixture was edited here or re-copied from a different corpus commit; re-copy it with git show "
            + "from the corpus commit named in this class's doc comment, never from a working tree.");
    }
}
