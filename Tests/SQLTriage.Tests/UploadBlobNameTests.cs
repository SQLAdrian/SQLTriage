/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane bundle-chain-ingest-hardening, member M3, I3): every blob name SQLTriage uploads passes the SQLDBA.ORG
/// chain's allow-list and keeps its route keyword, through ONE name function, <see cref="UploadBlobName"/>, applied once in
/// AzureBlobExportService.UploadCsvAsync (every upload path goes through it). Also M14: a local file goes up with its bytes
/// unchanged, so a UTF-8 BOM survives.
///
/// <para>The chain's rule is COPIED here (<see cref="ChainAccepts"/>), not read from the product, so a defect in the product's
/// own <see cref="UploadBlobName.IsSafe"/> cannot make this test agree with it. No test here reads a file outside this repo
/// (critic H8): the cross-repo tripwire that this copy still equals the loader is meta
/// <c>tools/nz-residency/Test-AppBlobNameRule.ps1</c>, which extracts <see cref="ChainAllowPattern"/>,
/// <see cref="ChainMaxLength"/> and <see cref="ChainDeviceStemPattern"/> from THIS file's text.</para>
///
/// <para>Upload paths are driven through the real Azure SDK into <see cref="RecordingHandler"/> (marker mode, synthetic
/// token): nothing leaves the box. Pins no product number: 200 is the chain's own limit, held in the copy below.</para>
/// </summary>
public sealed class UploadBlobNameTests : IDisposable
{
    // ---- THE COPY of the chain's rule: SQLDBA_data_tasks.hardened-draft.ps1 Test-BlobNameSafe (ops :410-424 at main bfe088b;
    // :649-663 at the lane loader f3bceb8). Case-SENSITIVE match (the loader uses -cmatch), \z not $, max 200 characters, no
    // leading or trailing '.' or ' ', no Windows device stem (the loader's -match there is case-INSENSITIVE).
    private const string ChainAllowPattern = @"\A[A-Za-z0-9._ -]+\z";
    private const int ChainMaxLength = 200;
    private const string ChainDeviceStemPattern = @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|\z)";

    internal static bool ChainAccepts(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Length > ChainMaxLength) return false;
        if (!Regex.IsMatch(name, ChainAllowPattern, RegexOptions.CultureInvariant)) return false;
        if (name.StartsWith('.') || name.StartsWith(' ')) return false;
        if (name.EndsWith('.') || name.EndsWith(' ')) return false;
        if (Regex.IsMatch(name, ChainDeviceStemPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        return true;
    }

    // The chain's route keywords (Get-FileRoutes, case-insensitive) and its known no-importer names.
    private static readonly string[] RouteKeywords =
        { "VulnerabilityAssessment", "quickview", "sqldba_sqlmagic", "sp_triage", "_sp_Blitz_", "sp_PerfCheck", "stpChecklist_Seguranca", "sp_ineachdb", "Check_BP_Servers" };

    // ---- The hostile set: meta tools/nz-residency/Test-NzKitBlobNames.ps1 (26 names, verbatim) plus the brief's N2-N6 shapes.
    public static IEnumerable<object[]> Hostile()
    {
        var kit = new List<string>
        {
            "._NEW2022_SQLDBA.ORG.sp_triage_20261029_062321.csv", "._NEW2022_x.csv", ".hidden.csv", "...csv", " lead.csv",
            "CON.csv", "con.x.csv", "NUL.csv.gz", "COM1.data.csv", "LPT9.csv", "aux_1.csv", "PRN", new string('a', 250) + ".csv",
            new string('b', 190) + "." + new string('e', 30), "a [b] (c).csv", "x..csv", "x.", "trail .csv", "x.csv.gz", "plain.csv",
            "KKelvin.csv", "longſ.csv", "école.csv", "İstanbul.csv", "semi;colon,comma=eq+plus#hash%pct.csv",
            "MSI_NEW2022_sp_Blitz_20261029_demo-test-sqlt.csv",
        };
        var brief = new List<string>
        {
            "._INST_SQLDBA.ORG.sp_triage_20261106_101500.csv",                                  // N2 (a .\INST connection)
            ".INST_sp_triage_20261106_101500.csv", "VulnerabilityAssessment_.INST_2026-11-06-101500.csv", // N3
            "srv,01_sp_triage_20261106_101500.csv", "o'brien_sp_triage_20261106_101500.csv",  // N4
            "(x)&[y]_sp_triage_20261106_101500.csv", "Données_sp_triage_20261106_101500.csv",
            "数据库_sp_triage_20261106_101500.csv", "Settings export Ü_default_20261106-101500.csv",
            new string('s', 300) + "_sp_triage_20261106_101500.csv",                           // N5
            "VulnerabilityAssessment_" + new string('v', 300) + "_2026-11-06-101500.csv",
            "Audit_" + new string('q', 120) + "_quickview_" + new string('r', 120) + "_20261106_101500.csv",
            "CON", "Aux.csv", "com9.csv.gz",                                                     // N6
        };
        return kit.Concat(brief).Select(n => new object[] { n });
    }

    private readonly RecordingHandler _http = new();
    private readonly IDisposable _seam;
    public UploadBlobNameTests() => _seam = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(_http));
    public void Dispose() => _seam.Dispose();

    private static string Shown(string n) => Regex.Replace(n.Length > 60 ? n.Substring(0, 60) + "..." : n, "[^A-Za-z0-9._ -]", "?");

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Every_hostile_name_maps_to_a_name_the_chain_accepts_and_keeps_its_route_and_ending(string name)
    {
        var leaf = UploadBlobName.SafeLeaf(name);
        ChainAccepts(leaf).Should().BeTrue($"the chain must accept the mapped leaf of [{Shown(name)}]: got [{Shown(leaf)}]");
        // What UploadCsvAsync adds after the rule (marker suffix, then .gz) must keep it accepted.
        ChainAccepts(SqldbaDefaultUpload.WithUploadSuffix(leaf) + ".gz").Should().BeTrue($"suffix and .gz on [{Shown(leaf)}]");
        ChainAccepts(SqldbaDefaultUpload.WithUploadSuffix(leaf)).Should().BeTrue();
        foreach (var kw in RouteKeywords.Where(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            leaf.Should().ContainEquivalentOf(kw, $"the route keyword of [{Shown(name)}] must survive");
        if (name.EndsWith(".csv.gz", StringComparison.Ordinal)) leaf.Should().EndWith(".csv.gz");
        else if (name.EndsWith(".csv", StringComparison.Ordinal)) leaf.Should().EndWith(".csv");
    }

    [Theory]
    [InlineData("localhost_Full_Audit_20261008_020000.csv")]   // SqldbaDefaultUploadTests.TwoInstallsNeverShareABlobName's leaf
    [InlineData("a.b_x.csv")]
    [InlineData("VulnerabilityAssessment_SRV01_2026-11-06-101500.csv")]
    [InlineData("VulnerabilityAssessment_.INST_2026-11-06-101500.csv")]
    [InlineData("MSI_NEW2022_sp_Blitz_20261029_demo-test-sqlt.csv")]
    [InlineData("SRV 01 sp_triage 20261106.csv")]
    [InlineData("x.csv.gz")]
    [InlineData("plain")]
    public void An_already_safe_name_is_returned_byte_identical(string name)
    {
        ChainAccepts(name).Should().BeTrue("the specimen itself must be safe");
        UploadBlobName.SafeLeaf(name).Should().BeSameAs(name, "an accepted leaf with room for the suffix is not rebuilt");
        UploadBlobName.ForUpload("ready/" + name).Should().Be("ready/" + name);
    }

    [Fact]
    public void A_long_name_keeps_its_keyword_stamp_and_extension()
    {
        var triage = UploadBlobName.SafeLeaf(new string('s', 300) + "_sp_triage_20261106_101500.csv");
        triage.Length.Should().BeLessThanOrEqualTo(ChainMaxLength - 12);
        triage.Should().EndWith("_sp_triage_20261106_101500.csv");
        var va = UploadBlobName.SafeLeaf("VulnerabilityAssessment_" + new string('v', 300) + "_2026-11-06-101500.csv");
        va.Should().StartWith("VulnerabilityAssessment_").And.EndWith("_2026-11-06-101500.csv");
        var export = UploadBlobName.SafeLeaf(new string('e', 150) + "_" + new string('n', 150) + "_20261106-101500.csv");
        export.Should().EndWith("_20261106-101500.csv");
        ChainAccepts(export).Should().BeTrue();
    }

    [Fact]
    public void It_never_throws_and_always_answers_a_chain_safe_leaf()
    {
        // Control characters, NUL, an astral character and lone surrogates are looped HERE, not passed as theory data, so no
        // test display name (and no TRX line) carries them.
        var inputs = new string?[]
        {
            null, "", "/", "ready/", "ready/.", "....", "\uD800", "\uDC00x.csv", "\u0000\u0001\u001F", "tab\there.csv",
            "nul\u0000byte_sp_triage_20261106_101500.csv", "emoji🛠_sp_triage_20261106_101500.csv", "half\uD800.csv",
            new string('é', 10000) + "/" + new string('￿', 500),
        };
        foreach (var name in inputs)
        {
            var act = () => UploadBlobName.ForUpload(name);
            act.Should().NotThrow();
            var full = UploadBlobName.ForUpload(name);
            var leaf = full.Substring(full.LastIndexOf('/') + 1);
            ChainAccepts(leaf).Should().BeTrue($"[{Shown(name ?? "<null>")}] -> [{Shown(full)}]");
            ChainAccepts(SqldbaDefaultUpload.WithUploadSuffix(leaf) + ".gz").Should().BeTrue();
            if (name is not null && name.Contains("sp_triage", StringComparison.Ordinal)) full.Should().Contain("sp_triage");
        }
    }

    [Fact]
    public void The_prefix_is_kept_and_only_the_leaf_is_mapped()
    {
        UploadBlobName.ForUpload("ready/._INST_sp_triage_20261106_101500.csv").Should().StartWith("ready/").And.NotContain("/.");
        UploadBlobName.ForUpload("a/b/c d,e.csv").Should().Be("a/b/c d_e.csv");
    }

    private static string LeafOf(string path) => path.Substring(path.LastIndexOf('/') + 1);

    [Fact]
    public async Task Every_upload_path_puts_a_leaf_the_chain_accepts()
    {
        // The three export members (BuildBlobName) and UploadLocalCsvAsync (the local file name, every product caller:
        // DiagnosticScriptRunner, ScheduledTaskEngine, SqlAssessmentService, Settings), plain and compressed.
        var dir = Path.Combine(Path.GetTempPath(), "m3-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var locals = new[]
        {
            "._INST_SQLDBA.ORG.sp_triage_20261106_101500.csv",
            "srv,o'k (1)&[2]_sp_triage_20261106_101500.csv",
            "Données_数据_sp_triage_20261106_101500.csv",
            "VulnerabilityAssessment_.INST_2026-11-06-101500.csv",
        };
        try
        {
            foreach (var compress in new[] { false, true })
            {
                var svc = MarkerService(Bundle(FullTierState.FreeTier, CommunityToken), compress: compress);
                foreach (var n in locals)
                {
                    var p = Path.Combine(dir, n);
                    File.WriteAllText(p, "a,b\n1,2\n");
                    var r = await svc.UploadLocalCsvAsync(p, "localhost");
                    r.Success.Should().BeTrue(r.Message);
                }
                (await svc.ExportRawCsvAsync("a\n1\n", "Données, ltd's (v2) & [x]", 1, "数据库\\INST")).Success.Should().BeTrue();
                (await svc.ExportKeyValueResultsAsync(new List<(string, string, string, string)> { ("c", "k", "s", "d") }, "sp_triage export", "SRV\\INST")).Success.Should().BeTrue();
                var dt = new DataTable(); dt.Columns.Add("a"); dt.Rows.Add("1");
                (await svc.ExportDataTableAsync(dt, new string('L', 300), ".\\INST")).Success.Should().BeTrue();
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort */ } }

        var puts = _http.Requests.Where(q => q.Method == "PUT").Select(q => q.Path).ToList();
        puts.Should().HaveCount(2 * (locals.Length + 3));
        foreach (var path in puts)
        {
            path.Should().StartWith("/sqlt-community/ready/");
            ChainAccepts(LeafOf(path)).Should().BeTrue($"PUT leaf [{Shown(LeafOf(path))}]");
        }
        puts.Count(p => p.Contains("sp_triage", StringComparison.OrdinalIgnoreCase)).Should().Be(2 * 4, "three triage files and the 'sp_triage export', per pass");
        puts.Count(p => p.Contains("VulnerabilityAssessment", StringComparison.Ordinal)).Should().Be(2);
        puts.Count(p => p.EndsWith(".csv.gz", StringComparison.Ordinal)).Should().Be(locals.Length + 3);
    }

    [Fact]
    public async Task A_local_file_uploads_its_bytes_unchanged()
    {
        // M14: a triage-family local file carries a UTF-8 BOM; the chain decodes by BOM (I5). The old path read the file as
        // text and re-encoded it without the BOM (3 bytes shorter) and turned UTF-16 into UTF-8.
        var dir = Path.Combine(Path.GetTempPath(), "m14-bytes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cases = new (string Name, byte[] Bytes)[]
        {
            ("bom_sp_triage_20261106_101500.csv", new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("\"ServerName\",\"x\"\r\n\"S\",\"é数\"\r\n")).ToArray()),
            ("nobom_sp_triage_20261106_101500.csv", Encoding.UTF8.GetBytes("a,b\r\n1,é\r\n")),
            ("utf16_sp_triage_20261106_101500.csv", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("a,b\r\n1,数\r\n")).ToArray()),
        };
        try
        {
            var svc = MarkerService(Bundle(FullTierState.FreeTier, CommunityToken));
            foreach (var (name, bytes) in cases)
            {
                var p = Path.Combine(dir, name);
                File.WriteAllBytes(p, bytes);
                (await svc.UploadLocalCsvAsync(p, "localhost")).Success.Should().BeTrue();
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort */ } }

        var puts = _http.Requests.Where(q => q.Method == "PUT").ToList();
        puts.Should().HaveCount(cases.Length);
        for (int i = 0; i < cases.Length; i++)
            puts[i].Length.Should().Be(cases[i].Bytes.LongLength, $"{cases[i].Name} must go up byte for byte");
    }
}
