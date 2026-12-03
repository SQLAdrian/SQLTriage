/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Two invariants over <c>Data/AuditLogService.cs</c>, read from its SYNTAX TREE (Roslyn), not
    /// from its characters, so a line wrap or a reformat cannot hide a site (CLAUDE.md generation
    /// discipline 2). Born 2026-10-16, lane audit-chain-reports-broken-when-log-file-locked.
    /// <list type="number">
    /// <item><b>One reader.</b> Every read of an audit-log file (a segment, a marker, the key meta)
    /// goes through the shared helpers, which open with share ReadWrite+Delete and retry a sharing
    /// violation. A direct <c>File.ReadLines</c> beside a writer is exactly what reported BROKEN on
    /// 2026-10-15. Key-material and anchor reads are on <see cref="AllowedDirectReads"/>, each with
    /// its reason; a read in any other method fails, and an allow-list entry with no read behind it
    /// fails too.</item>
    /// <item><b>No silent BROKEN.</b> Every switch (expression or statement) over
    /// <see cref="AuditLogService.ChainVerificationStatus"/> names EVERY member of the enum, so no
    /// member is labelled BROKEN / Broken / Critical by falling through a default arm. The member
    /// list is the compiled enum's, not a list written here.</item>
    /// </list>
    /// <para>WHAT IT CANNOT SEE (stated so it is not mistaken for more): a read whose receiver is
    /// an alias of <c>File</c> (<c>using F = System.IO.File</c>), a read through a delegate, a
    /// target-typed <c>new(...)</c> FileStream or StreamReader, and a read in another file. It matches the receiver NAME in the tree, it does not bind symbols.</para>
    /// </summary>
    public class AuditLogReadSiteCensusTests
    {
        private readonly ITestOutputHelper _out;
        public AuditLogReadSiteCensusTests(ITestOutputHelper output) => _out = output;

        private const string SourceRelative = "Data/AuditLogService.cs";

        /// <summary>The shared reader. Reads INSIDE these are the implementation, not offences.</summary>
        private static readonly HashSet<string> Helpers = new(StringComparer.Ordinal)
        {
            "OpenAuditFileForRead", "ReadAuditLines", "ReadAuditText",
        };

        /// <summary>Methods allowed a direct read, each with why it is not an audit-log file read.</summary>
        private static readonly Dictionary<string, string> AllowedDirectReads = new(StringComparer.Ordinal)
        {
            ["LoadOrCreateHmacKey"] = "reads the HMAC key file (key material, DPAPI-wrapped), never written by an appender",
            ["EnsureCurrentKeyArchived"] = "reads an archived key file to check its wrapping; key material, not the log",
            ["TryReadKeyFile"] = "reads an archived key file; key material, not the log",
            ["ArchivedKeyFileIsKeyShaped"] = "reads an archived key file to check its shape; key material, not the log",
            ["ReadChainAnchorOrThrow"] = "reads the out-of-band chain anchor, written atomically by replace, not appended",
            ["DescribeWrappingOf"] = "reads a key file to describe its wrapping; key material, not the log",
        };

        private static readonly HashSet<string> FileReadMethods = new(StringComparer.Ordinal)
        {
            "ReadLines", "ReadAllLines", "ReadAllText", "ReadAllBytes", "OpenRead", "OpenText", "Open",
            "ReadLinesAsync", "ReadAllLinesAsync", "ReadAllTextAsync", "ReadAllBytesAsync",
        };

        private static SyntaxNode Root()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName,
                                    SourceRelative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"{SourceRelative} not found under the repo root: {path}");
            return CSharpSyntaxTree.ParseText(File.ReadAllText(path), DdlHoleProvenance.ParseOptions).GetRoot();
        }

        /// <summary>The enclosing member's name: method, constructor (".ctor"), property or indexer.</summary>
        private static string EnclosingMember(SyntaxNode node)
        {
            foreach (var a in node.Ancestors())
            {
                switch (a)
                {
                    case MethodDeclarationSyntax m: return m.Identifier.ValueText;
                    case ConstructorDeclarationSyntax: return ".ctor";
                    case PropertyDeclarationSyntax p: return p.Identifier.ValueText;
                    case IndexerDeclarationSyntax: return "this[]";
                    case FieldDeclarationSyntax f: return f.Declaration.Variables.First().Identifier.ValueText;
                }
            }
            return "<type>";
        }

        private static string RightmostName(ExpressionSyntax e) => e switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax aq => aq.Name.Identifier.ValueText,
            _ => string.Empty,
        };

        private static bool HasArg(BaseArgumentListSyntax? args, string member) =>
            args != null && args.Arguments.Any(a =>
                a.Expression.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
                 .Any(m => m.ToString().EndsWith(member, StringComparison.Ordinal)));

        /// <summary>Every READ of a file in the tree, as (enclosing member, line, text).</summary>
        private static List<(string Member, int Line, string Text)> ReadSites(SyntaxNode root)
        {
            var sites = new List<(string, int, string)>();
            void Add(SyntaxNode n) => sites.Add((EnclosingMember(n),
                n.GetLocation().GetLineSpan().StartLinePosition.Line + 1, n.ToString().Split('\n')[0].Trim()));

            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (inv.Expression is not MemberAccessExpressionSyntax ma) continue;
                if (RightmostName(ma.Expression) != "File") continue;
                var name = ma.Name.Identifier.ValueText;
                if (!FileReadMethods.Contains(name)) continue;
                if (name == "Open" && HasArg(inv.ArgumentList, "FileAccess.Write")) continue; // a write
                Add(inv);
            }

            foreach (var obj in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                // An implicit `new(...)` has no type in the tree: not seen (see WHAT IT CANNOT SEE).
                string type = obj is ObjectCreationExpressionSyntax oc && oc.Type is NameSyntax tn
                    ? RightmostName(tn) : string.Empty;
                if (type == "StreamReader") { Add(obj); continue; }
                if (type != "FileStream") continue;
                bool readAccess = HasArg(obj.ArgumentList, "FileAccess.Read") || HasArg(obj.ArgumentList, "FileAccess.ReadWrite");
                bool anyAccess = readAccess || HasArg(obj.ArgumentList, "FileAccess.Write");
                // No FileAccess given: FileMode.Open defaults to ReadWrite, which can read.
                if (readAccess || (!anyAccess && HasArg(obj.ArgumentList, "FileMode.Open"))) Add(obj);
            }
            return sites;
        }

        [Fact]
        public void Every_audit_log_read_goes_through_the_shared_reader()
        {
            var root = Root();
            var sites = ReadSites(root);
            foreach (var s in sites.OrderBy(s => s.Line))
            {
                var verdict = Helpers.Contains(s.Member) ? "HELPER" : AllowedDirectReads.ContainsKey(s.Member) ? "ALLOWED" : "OFFENCE";
                _out.WriteLine($"{verdict,-8} {s.Member}:{s.Line}  {s.Text}");
            }

            // The haystack before the needle: the helpers exist and the enumerator sees reads in them.
            var declared = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                               .Select(m => m.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            foreach (var h in Helpers) Assert.True(declared.Contains(h), $"shared reader {h} is not declared");
            Assert.Contains(sites, s => s.Member == "OpenAuditFileForRead");
            Assert.Contains(sites, s => s.Member == "ReadAuditLines");

            var offences = sites.Where(s => !Helpers.Contains(s.Member) && !AllowedDirectReads.ContainsKey(s.Member))
                                .Select(s => $"{s.Member}:{s.Line}  {s.Text}").ToList();
            Assert.True(offences.Count == 0,
                "these reads in AuditLogService.cs bypass the shared reader (ReadAuditLines / ReadAuditText), so " +
                "they fail beside a writer and can turn a locked file into a verdict:\n" + string.Join("\n", offences));

            var stale = AllowedDirectReads.Keys.Where(k => !sites.Any(s => s.Member == k)).ToList();
            Assert.True(stale.Count == 0,
                "these allow-list entries name a method with no direct read, so their reason describes nothing: " +
                string.Join(", ", stale));
        }

        // ── Folder LISTING is a read site too (lane bundle-audit-log-unread-segments, M1/C8, 2026-10-26) ──

        private static readonly HashSet<string> DirectoryListMethods = new(StringComparer.Ordinal)
        {
            "GetFiles", "EnumerateFiles", "GetFileSystemEntries", "EnumerateFileSystemEntries",
            "GetDirectories", "EnumerateDirectories",
        };

        private const string ListingHelper = "GetAllSegmentsChronological";

        /// <summary>Methods that list the folder DIRECTLY, each with what a listing throw yields there.</summary>
        private static readonly Dictionary<string, string> AllowedDirectListings = new(StringComparer.Ordinal)
        {
            [ListingHelper] = "THE listing helper: it throws to its caller, and every caller is on HelperCallers",
            ["ReadEntries"] = "the day listing: caught, ONE folder entry (AuditUnreadSegment.Folder) and the day loop stops (R3/C9)",
            ["GetCurrentLogFile"] = "write path: a throw fails the flush, which requeues and fails over; not a read verdict (C8)",
            ["ApplyRetentionPolicy"] = "caught, Warning logged, deletes nothing (C8)",
            ["DescribeKeyMaterialScopes"] = "lists archived KEY files, not segments: caught, and the archived-key rows are omitted " +
                                            "with nothing saying so (reported by lane bundle-audit-log-unread-segments; not a segment read)",
        };

        /// <summary>Every caller of the listing helper, with what a listing throw yields there.</summary>
        private static readonly Dictionary<string, string> HelperCallers = new(StringComparer.Ordinal)
        {
            ["HasContentSegments"] = "best-effort catch, returns false: a race only, not client-visible",
            ["VerifyChainOnStartup"] = "startup quick-check: logs Error, sets no flag; the on-demand walk reports the listing failure (C3)",
            ["CheckTruncationAnchor"] = "startup only, after VerifyChainOnStartup's own listing; caught (Debug), flags nothing; the on-demand walk reports the listing failure",
            ["VerifyChain"] = "caught around the listing: UNREADABLE naming the folder; a MISSING folder stays BROKEN (R1/C1)",
            ["HasVerifiedKeyReplacementRecord"] = "caught: false, which only withholds the corroborating sentence",
            ["CorroborateHeadSignature"] = "caught: NotChecked",
            ["WitnessHeadIsOnDisk"] = "caught (IOException, UnauthorizedAccessException): null, and nothing is concluded from an " +
                "incomplete search, so no removal is raised (AuditChainWitness, lane gemini-tables-build batch 2)",
            ["AnchorReceiptStateFor"] = "caught: fail-open by its own ruling (a duplicate receipt record, never a missed one)",
            ["HasRecordedKeyChangeSince"] = "caught: false, not published (the head is omitted on Unreadable)",
            ["ReadEntries"] = "the newest lookup, inside the day-listing catch (R3/C9)",
        };

        /// <summary>Listing sites allowed to let a throw leave the method, each with why.</summary>
        private static readonly Dictionary<string, string> UncaughtListingAllowed = new(StringComparer.Ordinal)
        {
            [ListingHelper] = "the helper itself; its callers catch",
            ["GetCurrentLogFile"] = "called only from Flush's try, which requeues the batch",
        };

        /// <summary>True when <paramref name="node"/> sits in the TRY block of a try statement with a catch.</summary>
        private static bool InsideATryWithACatch(SyntaxNode node) =>
            node.Ancestors().OfType<TryStatementSyntax>().Any(t => t.Catches.Count > 0 && t.Block.Span.Contains(node.Span));

        [Fact]
        public void Every_audit_log_folder_listing_is_allow_listed_with_how_it_handles_a_listing_throw()
        {
            var root = Root();
            var listings = new List<(string Member, int Line, SyntaxNode Node)>();
            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (inv.Expression is not MemberAccessExpressionSyntax ma) continue;
                if (RightmostName(ma.Expression) != "Directory") continue;
                if (!DirectoryListMethods.Contains(ma.Name.Identifier.ValueText)) continue;
                listings.Add((EnclosingMember(inv), inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1, inv));
            }
            // A DirectoryInfo can list (GetFiles, EnumerateFiles ...): every creation is a listing site.
            foreach (var obj in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
                if (obj.Type is NameSyntax tn && RightmostName(tn) == "DirectoryInfo")
                    listings.Add((EnclosingMember(obj), obj.GetLocation().GetLineSpan().StartLinePosition.Line + 1, obj));

            var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(i => i.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == ListingHelper)
                .Select(i => (Member: EnclosingMember(i), Line: i.GetLocation().GetLineSpan().StartLinePosition.Line + 1, Node: (SyntaxNode)i))
                .ToList();

            foreach (var l in listings.OrderBy(l => l.Line))
                _out.WriteLine($"LISTING {l.Member}:{l.Line}  {(AllowedDirectListings.TryGetValue(l.Member, out var r) ? r : "OFFENCE")}");
            foreach (var c in calls.OrderBy(c => c.Line))
                _out.WriteLine($"CALLER  {c.Member}:{c.Line}  {(HelperCallers.TryGetValue(c.Member, out var r) ? r : "OFFENCE")}");

            // The haystack before the needle: the helper's own listing and the VerifyChain call are seen.
            Assert.Contains(listings, l => l.Member == ListingHelper);
            Assert.Contains(calls, c => c.Member == "VerifyChain");

            var offences = new List<string>();
            offences.AddRange(listings.Where(l => !AllowedDirectListings.ContainsKey(l.Member))
                                      .Select(l => $"direct listing in {l.Member}:{l.Line}"));
            offences.AddRange(calls.Where(c => !HelperCallers.ContainsKey(c.Member))
                                   .Select(c => $"unlisted caller of {ListingHelper} in {c.Member}:{c.Line}"));
            // STRUCTURE, not a promise in a reason string: every listing outside the two exempt sites sits
            // inside a try with a catch IN THE SAME METHOD, so a listing throw cannot leave it.
            offences.AddRange(listings.Concat(calls)
                .Where(s => !UncaughtListingAllowed.ContainsKey(s.Member) && !InsideATryWithACatch(s.Node))
                .Select(s => $"listing in {s.Member}:{s.Line} is not inside a try with a catch"));
            Assert.True(offences.Count == 0,
                "a folder listing that fails must be reported as \"could not read\", never as BROKEN, clean or absent; " +
                "list each site here with what a listing throw yields there:\n" + string.Join("\n", offences));

            var stale = AllowedDirectListings.Keys.Where(k => !listings.Any(l => l.Member == k))
                .Concat(HelperCallers.Keys.Where(k => !calls.Any(c => c.Member == k)))
                .Select(k => k).ToList();
            Assert.True(stale.Count == 0,
                "these allow-list entries name a method with no listing behind them, so their reason describes nothing: " +
                string.Join(", ", stale));
        }

        [Fact]
        public void Every_switch_over_chain_status_names_every_member()
        {
            var root = Root();
            var members = Enum.GetNames<AuditLogService.ChainVerificationStatus>();

            static IEnumerable<string> StatusNamesIn(SyntaxNode n) =>
                n.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
                 .Where(m => RightmostName(m.Expression) == "ChainVerificationStatus")
                 .Select(m => m.Name.Identifier.ValueText);

            var switches = new List<(string Member, int Line, HashSet<string> Named)>();
            foreach (var sw in root.DescendantNodes().OfType<SwitchExpressionSyntax>())
            {
                var named = sw.Arms.SelectMany(a => StatusNamesIn(a.Pattern)).ToHashSet(StringComparer.Ordinal);
                if (named.Count > 0)
                    switches.Add((EnclosingMember(sw), sw.GetLocation().GetLineSpan().StartLinePosition.Line + 1, named));
            }
            foreach (var sw in root.DescendantNodes().OfType<SwitchStatementSyntax>())
            {
                var named = sw.Sections.SelectMany(s => s.Labels).SelectMany(StatusNamesIn).ToHashSet(StringComparer.Ordinal);
                if (named.Count > 0)
                    switches.Add((EnclosingMember(sw), sw.GetLocation().GetLineSpan().StartLinePosition.Line + 1, named));
            }

            foreach (var s in switches.OrderBy(s => s.Line))
                _out.WriteLine($"{s.Member}:{s.Line}  names {string.Join(",", s.Named.OrderBy(x => x))}");

            // The haystack: the switches this census exists for must be among those it found.
            foreach (var expected in new[] { "StatusDetail", "StatusWordFor", "StatusLabelFor", "SeverityFor", "RunScheduledVerification" })
                Assert.True(switches.Any(s => s.Member == expected),
                    $"no switch over ChainVerificationStatus found in {expected}; the census's reading is broken");

            var gaps = switches
                .Select(s => (s, missing: members.Where(m => !s.Named.Contains(m)).ToList()))
                .Where(x => x.missing.Count > 0)
                .Select(x => $"{x.s.Member}:{x.s.Line} does not name {string.Join(", ", x.missing)}")
                .ToList();
            Assert.True(gaps.Count == 0,
                "a switch over ChainVerificationStatus that does not name a member sends it to the default arm, which " +
                "in this file means BROKEN / Broken / Critical:\n" + string.Join("\n", gaps));
        }
    }
}
