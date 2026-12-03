/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-U6-1 (lane service-first-U6): no storage credential literal exists in the compiled app. The SQLDBA.ORG upload
/// token comes from the SQLTriage bundle at the moment of use (SqldbaDefaultUpload), never from a constant.
///
/// <para><b>Structural, over PE metadata.</b> It reads every string the compiler emitted into the product assembly
/// under test: the <c>#US</c> heap (every <c>ldstr</c> literal, Razor markup included) and every string row of the
/// Constant table (const fields, parameter defaults). A compile-time concatenation (<c>"s" + "ig=..."</c>) is folded
/// into one literal by the compiler, so wrapping or splitting a literal in source cannot hide it from this census.
/// It is a TRIPWIRE, not a guarantee, against RUNTIME concatenation: a token assembled from pieces at run time never
/// exists as one literal, and nothing here can see it. Embedded manifest resources (SQLTriage.csproj embeds JSON, SQL
/// and text files) are not read either: they are neither in the #US heap nor in the Constant table. The source
/// character gate still covers the files those resources are built from.</para>
///
/// <para>The emptiness fact runs in every configuration. The Release fact pins what a Release assembly holds, so it
/// calls <see cref="ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn"/> first
/// (it FAILS in Debug, it never skips), and carries a positive control: the same reader must find the always-compiled
/// marker literal, so an absence is never vacuous. Never a secret here: the three shapes are assembled from parts.</para>
/// </summary>
public sealed class CompiledCredentialLiteralCensusTests
{
    private readonly ITestOutputHelper _out;
    public CompiledCredentialLiteralCensusTests(ITestOutputHelper output) => _out = output;

    // C1's set (the same three shapes as tools/scan-binary-credentials.ps1), each assembled from parts so this file
    // trips no character gate.
    private static readonly Regex[] Shapes =
    {
        new("s" + "ig=[A-Za-z0-9%+/=]{40,}"),
        new("Account" + "Key=[A-Za-z0-9+/=]{40,}"),
        new("SharedAccess" + "Key=[A-Za-z0-9+/=]{20,}"),
    };

    private static string ProductPath => typeof(SqldbaDefaultUpload).Assembly.Location;

    /// <summary>Every user string and every string constant in the assembly at <paramref name="path"/>.</summary>
    internal static List<string> CompiledStrings(string path)
    {
        var found = new List<string>();
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();

        if (md.GetHeapSize(HeapIndex.UserString) > 1)
        {
            var h = MetadataTokens.UserStringHandle(1);
            while (!h.IsNil)
            {
                found.Add(md.GetUserString(h));
                h = md.GetNextHandle(h);
            }
        }

        var rows = md.GetTableRowCount(TableIndex.Constant);
        for (var i = 1; i <= rows; i++)
        {
            var c = md.GetConstant(MetadataTokens.ConstantHandle(i));
            if (c.TypeCode != ConstantTypeCode.String || c.Value.IsNil) continue;
            var blob = md.GetBlobReader(c.Value);
            found.Add(blob.ReadUTF16(blob.Length));
        }
        return found;
    }

    [Fact]
    public void No_compiled_string_holds_a_storage_credential_shape()
    {
        var strings = CompiledStrings(ProductPath);
        _out.WriteLine($"{ProductPath}: {strings.Count} strings read");
        strings.Should().NotBeEmpty("the reader must have read the product assembly before an empty result means anything");

        var hits = strings
            .SelectMany(s => Shapes.Where(r => r.IsMatch(s)).Select(r => r.Match(s).Value[..Math.Min(4, r.Match(s).Value.Length)] + "****"))
            .ToList();
        hits.Should().BeEmpty("a storage credential compiled into the app ships to every install (INV-U6-1). The upload "
            + "token belongs in the SQLTriage bundle. Shapes found (first 4 chars only): " + string.Join(", ", hits));
    }

    [Fact]
    public void A_Release_build_carries_no_test_drop_target_and_the_marker_literal_is_read()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SqldbaDefaultUpload).Assembly, _out,
            "the absence of the DEBUG-only SQLTRIAGE_DROP_TARGET literal from a Release assembly");

        var strings = CompiledStrings(ProductPath);
        strings.Should().Contain(SqldbaDefaultUpload.AuthModeMarker,
            "positive control: the reader must find the always-compiled marker literal, or an absence below is vacuous");
        strings.Should().NotContain(s => s.Contains("SQLTRIAGE_DROP_" + "TARGET", StringComparison.Ordinal),
            "the test-account redirect is DEBUG only; a Release assembly must never be able to point the default drop "
            + "at another storage account");
    }
}
