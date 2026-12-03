/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// THE CARRIER AND READER CENSUSES of lane licence-watermark-per-customer (brief censuses C1, C2, C3 and HTML). All four
// are STRUCTURAL: they read the BUILT product assembly's IL through ProductIl (every call/newobj operand resolved to the
// MethodBase it names; async state machines and lambdas folded back to their owning member), never the source text, and
// they pin ZERO offenders plus a liveness floor, never a count (IL is configuration-specific: #if !SQLT_NO_REPORT_* changes
// how many PDF sites a profile compiles). Compiled and run on BOTH profiles: on community the marker members are no-ops,
// but the carrier sites still call them, so a new site that skips the seam goes red on either axis.
//
// C1  every member that calls QuestPDF GeneratePdf* also calls AssessmentPdf.BuildPdfMetadata, and BuildPdfMetadata
//     calls LicenceMarker.AppendToKeywords. WebView2 PrintToPdfAsync sites are ALLOW-LISTED (WebView2 sets no Keywords,
//     ruling M7): they carry no marker in this lane, and any NEW one goes red until it is listed with a reason.
// C2  every member that creates a zip (newobj ZipArchive, ZipFile.Open, ZipFile.CreateFromDirectory) sets the archive
//     comment through LicenceMarker.ZipComment + ZipArchive.set_Comment, or is allow-listed with a reason.
// C3  every member that reads BundleManifest.Corpus is inside BundleAccessor (the decoy exclusion lives there, I2), or is
//     allow-listed with a reason.
// HTML every ReportBundleService member that closes an HTML document (HtmlFoot) also opens it with HtmlHead, and HtmlHead
//     calls LicenceMarker.HtmlMetaTag.

using System.IO.Compression;
using System.Reflection;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Canary;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

// Lane licence-watermark-per-customer (2026-10-23): the IL censuses of the licence-marker carriers and corpus readers.
[PinsNoProductNumber("pins no number: asserts EMPTINESSES (QuestPDF sites without BuildPdfMetadata, WebView2 PDF sites and zip writers "
    + "outside their allow-lists, zip writers without the marker comment, BundleManifest.Corpus readers outside "
    + "BundleAccessor, HTML documents without HtmlHead) and PRESENCES (BuildPdfMetadata and HtmlHead call the marker; "
    + "the estate zip writer is seen; at least one site per census as a liveness floor); the sites it prints are information.")]
public sealed class LicenceMarkerCarrierCensusTests
{
    private readonly ITestOutputHelper _out;
    public LicenceMarkerCarrierCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>Owner key -> every callee its bodies (incl. state machines and lambdas) reach.</summary>
    private static Dictionary<string, List<MethodBase>> CalleesByOwner()
    {
        var d = new Dictionary<string, List<MethodBase>>(StringComparer.Ordinal);
        foreach (var (caller, callee) in ProductIl.AllCalls())
        {
            var key = ProductIl.OwnerOf(caller).Key;
            if (!d.TryGetValue(key, out var list)) d[key] = list = new List<MethodBase>();
            list.Add(callee);
        }
        return d;
    }

    private static bool Calls(List<MethodBase> callees, Type declaring, string name) =>
        callees.Any(c => ProductIl.Is(c, declaring, name));

    private static string Ns(MethodBase m) => m.DeclaringType?.Namespace ?? "";

    // ── C1 ───────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// WebView2 PDF sites: no marker in this lane (ruling M7; the orchestrator files one queue item for the class). MEASURED
    /// 2026-10-23 (lane-check lc-1/queued, community): the ONLY product members that call CoreWebView2.PrintToPdfAsync are
    /// the two PrintService methods. The pages the brief cited (DashboardToolbar, FullAudit, Governance) call
    /// PrintService.PrintToPdfAsync, and so do QuickCheck, Sessions and VulnerabilityAssessment; every one of them is
    /// covered by this one chokepoint entry.
    /// </summary>
    private static readonly Dictionary<string, string> PrintToPdfAllowList = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.PrintService"] =
            "PrintToPdfAsync and PrintHtmlToPdfAsync wrap WebView2 PrintToPdfAsync, which sets no Keywords (ruling M7)",
    };

    [Fact]
    public void Every_QuestPdf_site_sets_metadata_through_BuildPdfMetadata()
    {
        var byOwner = CalleesByOwner();
        var sites = byOwner.Where(kv => kv.Value.Any(c => c.Name.StartsWith("GeneratePdf", StringComparison.Ordinal)
                                                          && Ns(c).StartsWith("QuestPDF", StringComparison.Ordinal)))
                           .ToList();
        _out.WriteLine($"C1: {sites.Count} owner(s) call QuestPDF GeneratePdf*");
        foreach (var s in sites.OrderBy(s => s.Key)) _out.WriteLine("  " + s.Key);
        Assert.True(sites.Count >= 1, "liveness: no QuestPDF GeneratePdf site was found, so this census would pass over nothing");

        var offenders = sites.Where(s => !Calls(s.Value, typeof(AssessmentPdf), nameof(AssessmentPdf.BuildPdfMetadata)))
                             .Select(s => s.Key).ToList();
        Assert.True(offenders.Count == 0, "these PDF sites set no metadata through AssessmentPdf.BuildPdfMetadata, so their files "
            + "would carry no licence marker: " + string.Join(", ", offenders));

        var meta = typeof(AssessmentPdf).GetMethod(nameof(AssessmentPdf.BuildPdfMetadata), BindingFlags.Public | BindingFlags.Static)!;
        Assert.Contains(ProductIl.Callees(meta), c => ProductIl.Is(c, typeof(LicenceMarker), nameof(LicenceMarker.AppendToKeywords)));
    }

    [Fact]
    public void Every_WebView2_PrintToPdf_site_is_allow_listed_with_its_reason()
    {
        var byOwner = CalleesByOwner();
        var sites = byOwner.Where(kv => kv.Value.Any(c => c.Name == "PrintToPdfAsync"
                                                          && Ns(c).StartsWith("Microsoft.Web.WebView2", StringComparison.Ordinal)))
                           .Select(kv => kv.Key).OrderBy(k => k).ToList();
        _out.WriteLine($"C1 allow-list: {sites.Count} WebView2 PrintToPdfAsync owner(s)");
        foreach (var s in sites) _out.WriteLine("  " + s);
        var unlisted = sites.Where(s => !PrintToPdfAllowList.Keys.Any(t => s.StartsWith(t + ".", StringComparison.Ordinal))).ToList();
        Assert.True(unlisted.Count == 0, "a NEW WebView2 PDF site carries no licence marker; give it one or allow-list it with a "
            + "reason: " + string.Join(", ", unlisted));
    }

    // ── C2 ───────────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, string> ZipAllowList = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.Portal.Export.ExportPackBuilder.BuildZip"] =
            "the portal export pack is EXCLUDED by its rule X5 (ExportPackBuilder.cs:388-389; brief ruling M8)",
    };

    [Fact]
    public void Every_client_zip_writer_sets_the_marker_comment()
    {
        var byOwner = CalleesByOwner();
        bool CreatesZip(MethodBase c) =>
            (c is ConstructorInfo && c.DeclaringType == typeof(ZipArchive))
            || (c.DeclaringType == typeof(ZipFile) && (c.Name == "Open" || c.Name == "CreateFromDirectory" || c.Name == "OpenAsync"
                                                       || c.Name == "CreateFromDirectoryAsync"));
        var sites = byOwner.Where(kv => kv.Value.Any(CreatesZip)).Select(kv => kv.Key).OrderBy(k => k).ToList();
        _out.WriteLine($"C2: {sites.Count} zip-creating owner(s)");
        foreach (var s in sites) _out.WriteLine("  " + s + (ZipAllowList.TryGetValue(s, out var why) ? "   [allow-listed: " + why + "]" : ""));
        Assert.Contains("SQLTriage.Data.Services.ReportBundleService.BuildAuditEvidenceEstateZipAsync", sites);

        var offenders = sites.Where(s => !ZipAllowList.ContainsKey(s))
            .Where(s => !(Calls(byOwner[s], typeof(LicenceMarker), nameof(LicenceMarker.ZipComment))
                          && byOwner[s].Any(c => c.DeclaringType == typeof(ZipArchive) && c.Name == "set_Comment")))
            .ToList();
        Assert.True(offenders.Count == 0, "these zip writers do not set the archive comment from LicenceMarker.ZipComment: "
            + string.Join(", ", offenders));
    }

    // ── C3 ───────────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, string> CorpusReaderAllowList = new(StringComparer.Ordinal);

    [Fact]
    public void Only_BundleAccessor_reads_the_manifest_corpus()
    {
        var getter = typeof(BundleManifest).GetProperty(nameof(BundleManifest.Corpus))!.GetGetMethod()!;
        var readers = ProductIl.AllCalls().Where(p => p.Callee == getter || (p.Callee.DeclaringType == typeof(BundleManifest) && p.Callee.Name == "get_Corpus"))
            .Select(p => (Owner: ProductIl.OwnerOf(p.Caller), p.Caller)).ToList();
        _out.WriteLine($"C3: {readers.Count} IL read(s) of BundleManifest.Corpus");
        foreach (var r in readers.Select(r => r.Owner.Key).Distinct().OrderBy(k => k)) _out.WriteLine("  " + r);
        Assert.True(readers.Count >= 1, "liveness: no read of BundleManifest.Corpus was found");

        var offenders = readers.Where(r => r.Owner.Type != typeof(BundleAccessor) && !CorpusReaderAllowList.ContainsKey(r.Owner.Key))
                               .Select(r => r.Owner.Key).Distinct().ToList();
        Assert.True(offenders.Count == 0, "these members read BundleManifest.Corpus outside BundleAccessor, so they would see the "
            + "per-customer decoys BundleAccessor excludes: " + string.Join(", ", offenders));
    }

    // ── HTML ─────────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_report_bundle_HTML_document_opens_with_HtmlHead_and_HtmlHead_carries_the_marker()
    {
        var byOwner = CalleesByOwner();
        var rbs = typeof(ReportBundleService);
        var docs = byOwner.Where(kv => Calls(kv.Value, rbs, "HtmlFoot")).Select(kv => kv.Key).OrderBy(k => k).ToList();
        _out.WriteLine($"HTML: {docs.Count} ReportBundleService document builder(s)");
        foreach (var d in docs) _out.WriteLine("  " + d);
        Assert.True(docs.Count >= 1, "liveness: no member calls ReportBundleService.HtmlFoot");
        var offenders = docs.Where(d => !Calls(byOwner[d], rbs, "HtmlHead")).ToList();
        Assert.True(offenders.Count == 0, "these HTML documents do not open with HtmlHead, so they carry no sqlt-ref meta tag: "
            + string.Join(", ", offenders));

        var head = rbs.GetMethod("HtmlHead", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Contains(ProductIl.Callees(head), c => ProductIl.Is(c, typeof(LicenceMarker), nameof(LicenceMarker.HtmlMetaTag)));
    }

    // ── C4: the process source ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every marker test sets the licence id through <see cref="LicenceMarker.UseLicenseIdForTests"/>, so none of them would
    /// notice the real app never attaching its accessor (gate mutation g6, 2026-10-23: deleting the attach left every lane
    /// test green, and every client PDF, HTML report and zip would have shipped unmarked). So: every product member that
    /// constructs a <see cref="BundleAccessor"/> also calls <see cref="LicenceMarker.AttachProcessSource"/>.
    /// </summary>
    private static readonly Dictionary<string, string> AccessorWithoutAttachAllowList = new(StringComparer.Ordinal);

    [Fact]
    public void Every_product_member_that_constructs_a_BundleAccessor_attaches_it_as_the_marker_source()
    {
        var byOwner = CalleesByOwner();
        var makers = ProductIl.AllCalls().Where(p => ProductIl.Is(p.Callee, typeof(BundleAccessor), ".ctor"))
            .Select(p => ProductIl.OwnerOf(p.Caller))
            .Where(o => o.Type != typeof(BundleAccessor))   // a constructor chaining to another is not a construction
            .Select(o => o.Key).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        _out.WriteLine($"C4: {makers.Count} member(s) construct a BundleAccessor");
        foreach (var m in makers) _out.WriteLine("  " + m);
        Assert.True(makers.Count >= 1, "liveness: no product member constructs a BundleAccessor");
        var offenders = makers.Where(m => !Calls(byOwner[m], typeof(LicenceMarker), nameof(LicenceMarker.AttachProcessSource))
                                          && !AccessorWithoutAttachAllowList.ContainsKey(m)).ToList();
        Assert.True(offenders.Count == 0, "these members construct a BundleAccessor without LicenceMarker.AttachProcessSource, so "
            + "exports in that process would carry no licence marker: " + string.Join(", ", offenders));
    }
}
