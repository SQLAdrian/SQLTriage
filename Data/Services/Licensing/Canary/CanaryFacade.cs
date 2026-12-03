/* In the name of God, the Merciful, the Compassionate */

#nullable enable

namespace SQLTriage.Data.Services.Licensing.Canary;

// ── The per-customer watermark: the ONE seam every caller uses (lane licence-watermark-per-customer) ────────────────
//
// This file is compiled into BOTH profiles and ships in the public repo. It holds no derivation: in a FULL build each
// member delegates to the Full-only types under Canary\Premium\ (Compile-Removed from community by buildprofile.targets'
// premium group and denied by .handoff/.publicignore); in a COMMUNITY build (SQLT_NO_PREMIUM) every member is a no-op:
// no decoy is excluded and no export carries a marker.
//
// PREMISE H2 iii (lane licence-watermark-per-customer, 2026-10-23): the community build CAN unlock a Full bundle. Nothing
// in Data\Services\Licensing\ branches on the profile, and the activation test
// LicenseServiceTests.Initialize_WithValidFullBundle_SetsFullTier is compiled on the community axis too. So a Full
// bundle minted WITH decoys and opened in a community build would list its 3 decoys. Since 2026-11-21 decoys are ON by
// default for a new customer's bundle. The community facade excludes nothing: an accepted risk, because no paying client
// runs a community build with a Full bundle. The decoy derivation stays out of public code by ruling (H2).

/// <summary>
/// The decoy-exclusion seam (invariants I1, I2). <see cref="BundleAccessor.EnumerateCorpusYamlHandles"/> drops these keys
/// and <see cref="BundleAccessor.ReadCorpusYaml"/> / <see cref="BundleAccessor.ReadCorpusSqlFallback"/> refuse them; the
/// test double <c>FakeBundleAccessor</c> calls the same method. Guards: <c>SQLTriage.Tests.Gated.DecoyIdTwinVectorsTests</c>
/// (the twin against the shared vectors) and <c>SQLTriage.Tests.Gated.CanaryInertnessTests</c> (I2 through the REAL
/// accessor and catalogue loader); the readers of <c>BundleManifest.Corpus</c> are pinned to BundleAccessor by
/// <c>SQLTriage.Tests.LicenceMarkerCarrierCensusTests.Only_BundleAccessor_reads_the_manifest_corpus</c>.
/// </summary>
public static class CorpusDecoyFilter
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The corpus keys (<c>&lt;decoy id&gt;.md</c>, compared OrdinalIgnoreCase) of the v1 decoys derived from
    /// <paramref name="licenseId"/>. Empty when the licence id is absent or not a GUID (ruling H3: never throws), and
    /// always empty in a community build.
    /// </summary>
    public static IReadOnlySet<string> DecoyCorpusKeys(string? licenseId)
    {
#if SQLT_NO_PREMIUM
        return None;
#else
        try { return Premium.DecoyIdDerivation.DecoyCorpusKeys(licenseId); }
        catch { return None; }   // fail-safe: a derivation fault must never block a catalogue load
#endif
    }
}

/// <summary>
/// THE licence marker (invariants I3, I4): every client export with an INVISIBLE carrier writes it through these members,
/// and no writer formats the token itself. "Invisible" = not rendered in the document body; visible in file properties,
/// the archive comment or view-source (ruling M8). Carriers: PDF Keywords (<see cref="AssessmentPdf.BuildPdfMetadata"/>),
/// the HTML report head (<c>ReportBundleService.HtmlHead</c>) and the client zip comment
/// (<c>ReportBundleService.BuildAuditEvidenceEstateZipAsync</c>). Census: <c>SQLTriage.Tests.LicenceMarkerCarrierCensusTests</c>
/// (IL, both profiles); codec and decode-from-file proofs: <c>SQLTriage.Tests.Gated.LicenceMarkerCodecTests</c> and
/// <c>SQLTriage.Tests.Gated.LicenceMarkerExportDecodeTests</c>.
///
/// <para><b>Where the licence id comes from (call time, not DI time).</b> The bundle is unlocked AFTER the container is built,
/// so the marker reads <see cref="IBundleAccessor.LicenseId"/> when an export is written. The process source is the ONE
/// singleton accessor, attached by its DI registration (<c>ServiceCollectionExtensions</c>, the BundleAccessor line). A test
/// overrides it with <see cref="UseLicenseIdForTests"/>, an <see cref="AsyncLocal{T}"/> scope: it flows into the awaits of
/// the export it wraps and is invisible to every other test, so xunit's parallel classes cannot see each other's licence
/// id. (An injected seam would mean threading a parameter through 16 static PDF builders; the AsyncLocal keeps
/// <c>BuildPdfMetadata</c> static and its 16 call sites untouched.)</para>
/// </summary>
public static class LicenceMarker
{
    private static IBundleAccessor? s_process;
    private static readonly AsyncLocal<Scope?> s_scope = new();

    private sealed class Scope : IDisposable
    {
        internal readonly string? LicenseId;
        private readonly Scope? _previous;
        internal Scope(string? licenseId, Scope? previous) { LicenseId = licenseId; _previous = previous; }
        public void Dispose() => s_scope.Value = _previous;
    }

    /// <summary>
    /// Attaches the process's one bundle accessor (its DI registration only). FIRST attach wins: the desktop's container
    /// resolves the accessor at startup, and a later container in the same process (the browser lane,
    /// ServerModeService.RegisterSharedSingletons) is seeded with that same instance, so a second attach could only
    /// ever name an orphan.
    /// </summary>
    public static void AttachProcessSource(IBundleAccessor accessor) =>
        Interlocked.CompareExchange(ref s_process, accessor, null);

    /// <summary>
    /// Test seam: for the current async flow, the marker reads <paramref name="licenseId"/> (null = "no licence id")
    /// instead of the process accessor. Dispose to restore.
    /// </summary>
    public static IDisposable UseLicenseIdForTests(string? licenseId)
    {
        var s = new Scope(licenseId, s_scope.Value);
        s_scope.Value = s;
        return s;
    }

    /// <summary>The licence id the marker would encode now: the test scope's, else the process accessor's.</summary>
    internal static string? CurrentLicenseId()
    {
        if (s_scope.Value is { } scope) return scope.LicenseId;
        try { return Volatile.Read(ref s_process)?.LicenseId; }
        catch { return null; }
    }

    /// <summary>The v1 token for the current licence id, or null (no licence id, not a GUID, or a community build).</summary>
    public static string? CurrentToken()
    {
#if SQLT_NO_PREMIUM
        return null;
#else
        try { return Premium.LicenceMarkerCodec.Encode(CurrentLicenseId()); }
        catch { return null; }   // an export must never fail on its watermark
#endif
    }

    /// <summary>PDF Keywords: <paramref name="keywords"/> with <c>ref:&lt;token&gt;</c> appended (<c>;</c>-joined), or
    /// unchanged when there is no token.</summary>
    public static string? AppendToKeywords(string? keywords)
    {
        var token = CurrentToken();
        if (token is null) return keywords;
        return string.IsNullOrEmpty(keywords) ? "ref:" + token : keywords + ";ref:" + token;
    }

    /// <summary>The client zip archive comment: <c>ref:&lt;token&gt;</c>, or null when there is no token.</summary>
    public static string? ZipComment()
    {
        var token = CurrentToken();
        return token is null ? null : "ref:" + token;
    }

    /// <summary>The HTML head element <c>&lt;meta name="sqlt-ref" content="&lt;token&gt;"/&gt;</c>, or "" when there is no
    /// token. The token alphabet is <c>[0-9A-Z-]</c>, so it needs no escaping.</summary>
    public static string HtmlMetaTag()
    {
        var token = CurrentToken();
        return token is null ? string.Empty : "<meta name=\"sqlt-ref\" content=\"" + token + "\"/>";
    }

    /// <summary>Decodes the first valid marker in <paramref name="text"/> (any carrier's text). Always false in a
    /// community build, which carries no codec.</summary>
    public static bool TryDecode(string? text, out Guid licenseId)
    {
#if SQLT_NO_PREMIUM
        licenseId = Guid.Empty;
        return false;
#else
        return Premium.LicenceMarkerCodec.TryDecode(text, out licenseId);
#endif
    }
}
