/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using QuestPDF.Fluent;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane gemini-pdf, INV-PDF-1, call-site half; widened by lane change-plan-1, 2026-10-15; widened to all PDF
/// builders by lane pdf-keeptogether-every-pdf-builder, 2026-10-16): <b>every table DATA cell across every PDF builder is
/// the receiver of <c>PdfKeepTogether.KeepTogether()</c></b>, so a row no taller than KeepTogetherPt never splits across a page.
///
/// <para>The census reads the compiled code (IL) over every product method in the product assembly, attributes each
/// method to its source document through the embedded portable PDB, and asserts that every data cell has
/// <c>KeepTogether()</c> as its next call (or matches a declared exemption in <c>Exempt</c>).</para>
///
/// <para><b>The instrument: the compiled IL, not a Roslyn tree.</b> The test project carries no Microsoft.CodeAnalysis
/// package, so this reads STRUCTURE from the IL (the house precedent: AlertQueryConnectionPhaseCensusTests), on
/// <see cref="I1ConfigStoreAnalyzer"/>'s decoder. A data cell is a call to <c>QuestPDF.Fluent.TableDescriptor.Cell()</c>;
/// a header cell is a call to the DIFFERENT method <c>TableCellDescriptor.Cell()</c> (the <c>h</c> inside
/// <c>table.Header(h =&gt; ...)</c>), so "outside a Header lambda" is the declaring type, not a text position. The cell
/// must be the receiver: the very next instruction after the <c>Cell()</c> call must be the call to <c>KeepTogether</c>
/// (no IL sits between them, because <c>ITableCellContainer</c> to <c>IContainer</c> is an implicit reference
/// conversion).</para>
///
/// <para><b>Files, from the embedded portable PDB.</b> Each method is attributed to its source file through the PDB, for
/// the printed per-file counts and the liveness floors. The Release build embeds the PDB (SQLTriage.csproj
/// DebugType=embedded); a Debug build does not, which is why this class asks for the build configuration. A builder
/// compiled out of a profile is simply absent: AccessSurface, RiskReport and RoadmapPdfBuilder in community, and
/// PerformanceReport (<c>PerfCell</c>) in every build without <c>-p:SQLTriagePrivate=true</c>. lane-check never passes that
/// switch, so only the full+private record row puts PerfCell under this census (PROVED 2026-10-16 by the antigravity
/// desk: removing KeepTogether from PerfCell stayed GREEN under lane-check's full profile).</para>
///
/// <para>It pins no count (liveness floors of 1 only). Its limit: it sees direct calls to <c>TableDescriptor.Cell()</c>.
/// A cell built in a helper method is checked in the helper (attributed to the helper's file); a cell built through
/// reflection is invisible to it.</para>
/// </summary>
public sealed class PdfKeepTogetherCensusTests
{
    private const string AssessmentFile = "/Data/Services/AssessmentPdf.cs";
    private const string ChangePlanFile = "/Data/Services/ChangePlan/ChangePlanPdf.cs";
    private const string ChangeVerificationFile = "/Data/Services/ChangeVerification/ChangeVerificationPdf.cs";
    private const string PrincipalTraceFile = "/Data/Services/AccessSurface/PrincipalTracePdf.cs";
    private const string SodMatrixFile = "/Data/Services/AccessSurface/SodMatrixPdf.cs";
    private const string RiskAssessmentFile = "/Data/Services/RiskReport/RiskAssessmentPdf.cs";
    private const string RoadmapFile = "/Data/Services/RoadmapPdfBuilder.cs";
    private const string PerformanceReportFile = "/Data/Services/PerformanceReport/AssessmentPdf.PerformanceReport.cs";

    /// <summary>
    /// Explicit exemptions for cells that cannot take KeepTogether without breaking page layout (INV-4).
    /// Maps full type name and method ("&lt;TypeFullName&gt;.&lt;MethodName&gt;") to a one-line reason.
    /// The census asserts that every entry matches at least one cell (no dead exemptions).
    /// </summary>
    private static readonly Dictionary<string, string> Exempt = new();

    private readonly ITestOutputHelper _out;

    public PdfKeepTogetherCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>MethodDef row number -> source document path, read from the embedded portable PDB.</summary>
    private static Dictionary<int, string> MethodDocuments(Assembly asm)
    {
        using var stream = File.OpenRead(asm.Location);
        using var pe = new PEReader(stream);
        var entry = pe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToList();
        Assert.True(entry.Count == 1, $"{asm.Location} carries {entry.Count} embedded portable PDB entries; this census needs exactly one (Release build)");
        using var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry[0]);
        var md = provider.GetMetadataReader();
        var map = new Dictionary<int, string>();
        foreach (var h in md.MethodDebugInformation)
        {
            var info = md.GetMethodDebugInformation(h);
            var doc = info.Document;
            if (doc.IsNil && !info.SequencePointsBlob.IsNil)
                doc = info.GetSequencePoints().Select(sp => sp.Document).FirstOrDefault(d => !d.IsNil);
            if (doc.IsNil) continue;
            map[MetadataTokens.GetRowNumber(h)] = md.GetString(md.GetDocument(doc).Name).Replace('\\', '/');
        }
        return map;
    }

    private static bool IsCall(I1ConfigStoreAnalyzer.Instr i) => i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt;

    [Fact]
    public void Every_table_data_cell_in_the_required_PDF_files_is_the_receiver_of_KeepTogether()
    {
        var asm = typeof(AssessmentPdf).Assembly;
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            asm, _out, "no count is pinned; the census needs the embedded portable PDB the Release build carries "
                     + "to attribute each method to its file (liveness floors of 1 only)");

        var dataCell = typeof(TableDescriptor).GetMethod("Cell", Type.EmptyTypes);
        var headerCell = typeof(TableCellDescriptor).GetMethod("Cell", Type.EmptyTypes);
        // (a) the ONE helper, on its own type; AssessmentPdf no longer carries a copy.
        var keep = typeof(PdfKeepTogether).GetMethod("KeepTogether", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(dataCell);
        Assert.NotNull(headerCell);
        Assert.NotNull(keep);
        Assert.NotEqual(dataCell, headerCell);
        Assert.Null(typeof(AssessmentPdf).GetMethod("KeepTogether", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static));

        var docs = MethodDocuments(asm);
        string? DocOf(MethodBase m) => docs.TryGetValue(m.MetadataToken & 0xFFFFFF, out var d) ? d : null;

        var dataSites = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var headerSites = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var compliantSites = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var offenders = new List<string>();
        var matchedExemptions = new HashSet<string>(StringComparer.Ordinal);

        // (b) EVERY product method that calls TableDescriptor.Cell(), from the IL.
        foreach (var type in I1ConfigStoreAnalyzer.TypesOf(asm))
        foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(type))
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il is null) continue;
            var doc = DocOf(m) ?? "(no document)";
            var code = I1ConfigStoreAnalyzer.Decode(il);
            for (var k = 0; k < code.Count; k++)
            {
                if (!IsCall(code[k])) continue;
                var target = I1ConfigStoreAnalyzer.Resolve(m.Module, code[k].Token, m);
                if (target == headerCell)
                {
                    headerSites[doc] = headerSites.GetValueOrDefault(doc, 0) + 1;
                    continue;
                }
                if (target != dataCell) continue;

                dataSites[doc] = dataSites.GetValueOrDefault(doc, 0) + 1;

                var next = k + 1 < code.Count && IsCall(code[k + 1])
                    ? I1ConfigStoreAnalyzer.Resolve(m.Module, code[k + 1].Token, m) : null;
                var methodKey = $"{type.FullName}.{m.Name}";
                var site = $"{methodKey} IL_{code[k].Offset:X4}: next call is {(next is null ? "(none)" : next.DeclaringType?.Name + "." + next.Name)}";

                if (next == keep)
                {
                    compliantSites[doc] = compliantSites.GetValueOrDefault(doc, 0) + 1;
                }
                else if (Exempt.TryGetValue(methodKey, out var reason))
                {
                    matchedExemptions.Add(methodKey);
                    compliantSites[doc] = compliantSites.GetValueOrDefault(doc, 0) + 1;
                    _out.WriteLine($"EXEMPT {doc} {site} : {reason}");
                }
                else
                {
                    offenders.Add(doc + " " + site);
                }
            }
        }

        // Print counts for all files with data or header cells
        var allDocs = dataSites.Keys.Concat(headerSites.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d, StringComparer.Ordinal);
        foreach (var doc in allDocs)
        {
            var dataCount = dataSites.GetValueOrDefault(doc, 0);
            var compliantCount = compliantSites.GetValueOrDefault(doc, 0);
            var headerCount = headerSites.GetValueOrDefault(doc, 0);
            _out.WriteLine($"{doc}: table data cells {dataCount}; compliant {compliantCount}; header cells {headerCount}");
        }

        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o);

        // Dead exemption assertion: every entry in Exempt must match at least one call site
        var deadExemptions = Exempt.Keys.Where(k => !matchedExemptions.Contains(k)).ToList();
        Assert.True(deadExemptions.Count == 0, $"Dead exemption(s) in Exempt: {string.Join(", ", deadExemptions)}");

        int DataSitesFor(string suffix) =>
            dataSites.Where(kv => kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
        int HeaderSitesFor(string suffix) =>
            headerSites.Where(kv => kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);

        Assert.True(DataSitesFor(AssessmentFile) > 0, "the census found no TableDescriptor.Cell() call in AssessmentPdf.cs; the PDB scoping is broken, so an empty offender list means nothing");
        Assert.True(HeaderSitesFor(AssessmentFile) > 0, "the census found no header cell in AssessmentPdf.cs; the data/header split is not being seen");

        if (BuildModules.Reports.ChangePlan)
            Assert.True(DataSitesFor(ChangePlanFile) > 0, "ChangePlanPdf.cs is compiled in this profile but the census saw none of its table cells");
        if (BuildModules.Reports.ChangePlan)   // lane change-plan-3: the Before/after PDF ships with the change plan
            Assert.True(DataSitesFor(ChangeVerificationFile) > 0, "ChangeVerificationPdf.cs is compiled in this profile but the census saw none of its table cells");

        if (asm.GetType("SQLTriage.Data.Services.RoadmapPdfBuilder") is not null)
            Assert.True(DataSitesFor(RoadmapFile) > 0, "RoadmapPdfBuilder is present in this build but the census saw none of its table cells");

        if (asm.GetType("SQLTriage.Data.Services.SodMatrixPdf") is not null)
            Assert.True(DataSitesFor(SodMatrixFile) > 0, "SodMatrixPdf is present in this build but the census saw none of its table cells");

        if (asm.GetType("SQLTriage.Data.Services.PrincipalTracePdf") is not null)
            Assert.True(DataSitesFor(PrincipalTraceFile) > 0, "PrincipalTracePdf is present in this build but the census saw none of its table cells");

        if (asm.GetType("SQLTriage.Data.Services.RiskReport.RiskAssessmentPdf") is not null)
            Assert.True(DataSitesFor(RiskAssessmentFile) > 0, "RiskAssessmentPdf is present in this build but the census saw none of its table cells");

        if (typeof(AssessmentPdf).GetMethod("BuildPerformanceAnalysisReport", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is not null)
            Assert.True(DataSitesFor(PerformanceReportFile) > 0, "AssessmentPdf.BuildPerformanceAnalysisReport is present in this build but the census saw none of its table cells");

        Assert.True(offenders.Count == 0, $"{offenders.Count} table data cell(s) in PDF builders do not go through KeepTogether(): "
                                          + string.Join("; ", offenders));
    }
}
