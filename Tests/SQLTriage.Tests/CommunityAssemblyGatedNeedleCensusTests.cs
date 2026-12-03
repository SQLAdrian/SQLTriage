/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// L-INV-3 (lane community-leak-accesssurface-cite, 2026-09-29): THE NEXT GATED NAME IN THE COMMUNITY PRODUCT
    /// ASSEMBLY FAILS <c>dotnet test</c>, NOT A PUBLISH. On 2026-09-26 (<c>e831725e</c>) a test-only cite in the
    /// always-compiled MonitoringLoginPermissions.cs named Data/Services/AccessSurface/AccessSurfaceCollector.cs; the
    /// string compiled into the community SQLTriage.dll, and it surfaced only three days later, when the community
    /// publish verifier refused a publish (service-first-U1 gate, finding G-07). Nothing in <c>dotnet test</c> scanned
    /// the real community product DLL for the verifier's needles; this does.
    ///
    /// <para>⚠ A TRIPWIRE MIRRORING THE VERIFIER, NOT THE GUARANTEE (CLAUDE.md generation rule 2(b)): it scans
    /// CHARACTERS, i.e. the raw bytes of the whole DLL file, exactly as the verifier does. THE AUTHORITY is
    /// scripts/verify-community-build.ps1, run at every community publish by the MSBuild target
    /// SQLTriageVerifyCommunityPublish (buildprofile.targets). This test re-implements the verifier's byte rule so the
    /// same hit shows up at test time; where the two ever disagree, the verifier is right and this test is stale.
    /// Differences it knows of: it scans only the product assembly (the verifier scans every published file), and
    /// it runs on the test build's configuration (lane-check tests Release; the publish recipe is Debug).</para>
    ///
    /// <para>THE RULE, re-implemented from scripts/shipartifact.ps1 (New-SqltNeedleSet and
    /// Measure-SqltNeedleReference, the reference implementation the fast scanner is held equal to): every needle
    /// is matched as UTF-16LE (stride 2) and as UTF-8 (stride 1), ordinal and case-sensitive, over the whole file.
    /// Route needles are Standalone: a hit does not count when the next character is <c>[-A-Za-z0-9_]</c> (for
    /// UTF-16, only when the byte after that character is 0). No primitive is shared with EmbeddedSourceAnalyzer
    /// (house convention). THE NEEDLES are loaded as verify-community-build.ps1 loads them: every line of
    /// .handoff/gated-routes.txt trimmed, blank and <c>#</c> lines dropped (that drop is how its "DELIBERATELY NOT
    /// LISTED" blocks are honoured).</para>
    ///
    /// <para>BOTH PROFILES, NO SKIP (the repo has no community-only test mechanism). The profile is read FROM THE
    /// ASSEMBLY, as EmbeddedSourceCensusTests does: AccessSurfaceCollector is Compile-Removed from community, so its
    /// presence is the discriminator, and ConfigFileHelper (a type community keeps) proves the lookup works.
    /// COMMUNITY: zero hits. FULL: at least one hit, because the gated types legitimately exist there, so the
    /// scanner must FIND them: the positive control that stops a broken scan reading as clean (the verifier's own
    /// doctrine, Test-SqltScannerInstrument in shipartifact.ps1).</para>
    ///
    /// <para>.handoff/ IS DEV-ONLY, BUT THIS FILE IS NOT: .handoff/.publicallow allows Tests/** and .handoff/.publicignore
    /// denies neither this class nor CommunitySurfaceCensusTests (which asserts the same list exists), so the next curated
    /// public snapshot carries both. It fails CLOSED when the list is missing or yields no needle, and also when .handoff/
    /// itself is absent, so in a public tree it goes red, as CommunitySurfaceCensusTests already would. Before the next
    /// publish-public, deny both in .handoff/.publicignore or give both the verifier's public-tree skip
    /// (verify-community-build.ps1, 'skipped-public-tree').</para>
    /// </summary>
    public sealed class CommunityAssemblyGatedNeedleCensusTests
    {
        private readonly ITestOutputHelper _out;
        public CommunityAssemblyGatedNeedleCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>The product assembly this test run was built against (the copy staged for THIS run).</summary>
        private static Assembly Product => typeof(ConfigFileHelper).Assembly;

        [Fact]
        public void The_community_product_assembly_carries_no_gated_route_needle()
        {
            var needles = LoadNeedles(RawPassedScan.RepoRoot().FullName);
            _out.WriteLine($"needles loaded from .handoff/gated-routes.txt: {needles.Count}");

            var isFull = Product.GetType("SQLTriage.Data.Services.AccessSurfaceCollector", throwOnError: false) is not null;
            if (!isFull)
                Assert.True(Product.GetType("SQLTriage.Data.ConfigFileHelper", throwOnError: false) is not null,
                    "neither the community-EXCLUDED type (AccessSurfaceCollector) nor a type community KEEPS (ConfigFileHelper) " +
                    "resolved from the product assembly: a broken reflection lookup, not a community build.");
            _out.WriteLine($"profile detected from the assembly: {(isFull ? "FULL" : "COMMUNITY")}");

            var path = Product.Location;
            Assert.False(string.IsNullOrEmpty(path), "the product assembly has no Location, so there is no file to scan");
            var data = File.ReadAllBytes(path);
            _out.WriteLine($"scanned: {path} ({data.Length} bytes)");
            Assert.True(data.Length > 0, "the product assembly file is empty");

            var hits = Scan(data, needles);
            foreach (var h in hits.Take(40))
                _out.WriteLine($"hit: '{h.Needle}' as {h.Encoding}, {h.Count}x, first at byte {h.FirstOffset}");

            if (isFull)
            {
                Assert.True(hits.Count > 0,
                    "POSITIVE CONTROL FAILED: a FULL build carries the gated types, so the scanner must find at least one " +
                    "gated needle in it, and it found none. The scan or the needle list is broken, and a community " +
                    "'zero hits' from this test would mean nothing.");
            }
            else
            {
                Assert.True(hits.Count == 0,
                    "the COMMUNITY product assembly carries gated-route needle(s), which the community publish verifier " +
                    "(scripts/verify-community-build.ps1) will refuse:" + Environment.NewLine +
                    string.Join(Environment.NewLine, hits.Select(h => $"  '{h.Needle}' as {h.Encoding}, {h.Count}x, first at byte {h.FirstOffset}")) +
                    Environment.NewLine + "CHECK: a string literal (a const counts: it is kept in metadata) or a type/member " +
                    "name in an always-compiled file names a gated route or type. Move it behind the full-profile " +
                    "Compile-Remove, or out of product code (test-only data belongs in the test project).");
            }
        }

        /// <summary>The re-implemented rule agrees with the reference implementation on the cases it distinguishes
        /// (shipartifact.ps1 Measure-SqltNeedleReference): the boundary is the NEXT character, in each encoding.</summary>
        [Fact]
        public void The_byte_rule_matches_the_verifiers_boundary_cases()
        {
            int U8(string hay, string needle) => Count(Encoding.UTF8.GetBytes(hay), Encoding.UTF8.GetBytes(needle), 1);
            int U16(byte[] hay, string needle) => Count(hay, Encoding.Unicode.GetBytes(needle), 2);

            Assert.Equal(1, U8("x /premium\"", "/premium"));        // next char is a quote: a hit
            Assert.Equal(1, U8("x /premium", "/premium"));          // end of data: a hit
            Assert.Equal(1, U8("/premium/x", "/premium"));          // '/' is not a token char: a hit
            Assert.Equal(0, U8("/premium-plus", "/premium"));       // '-' continues the token: not a hit
            Assert.Equal(0, U8("/premium_x /premiumA", "/premium")); // '_' and a letter: not hits
            Assert.Equal(0, U8("/Premium", "/premium"));            // case-sensitive
            Assert.Equal(2, U8("/premium /premium", "/premium"));

            Assert.Equal(1, U16(Encoding.Unicode.GetBytes("/premium\""), "/premium"));
            Assert.Equal(0, U16(Encoding.Unicode.GetBytes("/premiumX"), "/premium"));
            // UTF-16: a token char whose next byte is NOT 0 is not a UTF-16 character boundary, so the hit counts.
            var odd = Encoding.Unicode.GetBytes("/premium").Concat(new byte[] { (byte)'X', 0x41 }).ToArray();
            Assert.Equal(1, U16(odd, "/premium"));
            // UTF-16 token char at the very end with no following byte: counts (the reference needs ni+1 < length).
            var tail = Encoding.Unicode.GetBytes("/premium").Concat(new byte[] { (byte)'X' }).ToArray();
            Assert.Equal(1, U16(tail, "/premium"));
        }

        internal sealed record Hit(string Needle, string Encoding, int Count, int FirstOffset);

        /// <summary>verify-community-build.ps1's loader: trim, drop blank and '#' lines. Fails CLOSED (see the class
        /// comment) when .handoff/ is absent, the list is missing, or it yields no needle.</summary>
        internal static List<string> LoadNeedles(string repoRoot)
        {
            var handoff = Path.Combine(repoRoot, ".handoff");
            Assert.True(Directory.Exists(handoff),
                ".handoff/ is absent under " + repoRoot + ". This census is dev-tree-only (see the class comment): it must " +
                "not pass over nothing.");
            var listPath = Path.Combine(handoff, "gated-routes.txt");
            Assert.True(File.Exists(listPath), "gated-route list missing at " + listPath + " while .handoff/ is present (fail-closed, as the verifier)");
            var needles = File.ReadAllLines(listPath)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            Assert.True(needles.Count > 0, "gated-route list at " + listPath + " yields ZERO needles: the scan would pass vacuously (fail-closed, as the verifier)");
            return needles;
        }

        internal static List<Hit> Scan(byte[] data, IReadOnlyList<string> needles)
        {
            var hits = new List<Hit>();
            foreach (var n in needles)
            {
                foreach (var (enc, bytes, stride) in new[] { ("UTF-16LE", System.Text.Encoding.Unicode.GetBytes(n), 2), ("UTF-8", System.Text.Encoding.UTF8.GetBytes(n), 1) })
                {
                    var c = Count(data, bytes, stride, out var first);
                    if (c > 0) hits.Add(new Hit(n, enc, c, first));
                }
            }
            return hits;
        }

        internal static int Count(byte[] data, byte[] needle, int stride) => Count(data, needle, stride, out _);

        /// <summary>shipartifact.ps1 Measure-SqltNeedleReference with Standalone = $true (every route needle is
        /// Standalone in verify-community-build.ps1). Overlapping matches are counted, as the reference does.</summary>
        internal static int Count(byte[] data, byte[] needle, int stride, out int firstOffset)
        {
            firstOffset = -1;
            var count = 0;
            if (needle.Length == 0) return 0;
            var span = new ReadOnlySpan<byte>(data);
            var start = 0;
            while (start <= data.Length - needle.Length)
            {
                var idx = span.Slice(start).IndexOf(needle);
                if (idx < 0) break;
                var i = start + idx;
                start = i + 1;
                var ni = i + needle.Length;
                var nextIsTokenChar = stride == 2
                    ? ni + 1 < data.Length && data[ni + 1] == 0 && IsTokenChar(data[ni])
                    : ni < data.Length && IsTokenChar(data[ni]);
                if (nextIsTokenChar) continue;
                if (count == 0) firstOffset = i;
                count++;
            }
            return count;
        }

        /// <summary>'[-A-Za-z0-9_]'. The reference casts one byte to a char and matches it with PowerShell's
        /// case-insensitive -match; no byte value 0x80-0xFF case-folds into that class, so ASCII is the whole set.</summary>
        private static bool IsTokenChar(byte b) =>
            b == (byte)'-' || b == (byte)'_' || (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z');
    }
}
