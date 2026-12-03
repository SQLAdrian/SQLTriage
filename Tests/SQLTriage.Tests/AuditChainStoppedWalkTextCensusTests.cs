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

namespace SQLTriage.Tests
{
    /// <summary>
    /// A client-visible text about the audit chain keys on the STOP, never on the status word alone
    /// (lane audit-chain-stopped-walk, 2026-10-16; gate notes N1 and N2 of lane audit-chain-locked).
    /// <para>
    /// N1: the compliance bundle said "full-chain verification of all N retained entries across every
    /// segment" over a walk that had stopped part-way. N2: an Unreadable result folded to BROKEN by a
    /// truncation finding kept "This is not a tamper finding." beside "Entries appear to have been REMOVED".
    /// </para>
    /// <para>
    /// THE ENUMERATION IS FROM THE CODE. The statuses a stopped walk can reach come from
    /// <c>AuditLogService.StatusFromWalk</c> itself, over every 0/1 combination of its other inputs; each is
    /// folded through every anchor state the fold distinguishes; and each pair is rendered by the three
    /// composers a client reads (the compliance statement, the folded detail that the on-screen banner and
    /// the AuditChainVerified entry print, and the exported verification report). The structural half,
    /// <see cref="Only_the_fold_reads_StatusDetail"/>, holds the premise that makes those three the whole
    /// set: no app code reads <c>StatusDetail</c> except the fold.
    /// </para>
    /// </summary>
    public class AuditChainStoppedWalkTextCensusTests : IDisposable
    {
        private const string Stop = "audit-2026-10-16.jsonl (it was locked by another open handle)";
        private const string Truncation = "the checkpoint names 9 entries and the log holds 5";
        private const string AnchorIndeterminate = "the out-of-band checkpoint could not be read";
        private const string Exculpation = "This is not a tamper finding.";

        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var dir in _dirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup; ignore */ }
            }
            GC.SuppressFinalize(this);
        }

        private AuditLogService OpenService()
        {
            var dir = Path.Combine(Path.GetTempPath(), "audit-stopped-walk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return new AuditLogService(dir, startFlushTimer: false);
        }

        private static AuditLogService.ChainVerificationResult Result(
            int broken, int link, int dup, int indet, int unver, int restart, string? stop) =>
            new(Intact: false, EntryCount: 5, FirstEntry: null, LastEntry: null, VerifiedAt: new DateTime(2026, 10, 16, 4, 0, 0, DateTimeKind.Utc),
                Status: AuditLogService.StatusFromWalk(broken, link, dup, stop is not null, indet, unver, restart),
                BrokenCount: broken, UnverifiableCount: unver, IndeterminateCount: indet, LinkBreakCount: link,
                RestartCount: restart, DuplicateEntryCount: dup, FirstUnreadableDetail: stop);

        /// <summary>Every (walk, fold) pair a stopped walk can produce, enumerated from StatusFromWalk.</summary>
        public static IEnumerable<object[]> StoppedCases()
        {
            var folds = new (string? Truncation, string? Indeterminate)[]
            {
                (null, null), (Truncation, null), (null, AnchorIndeterminate), (Truncation, AnchorIndeterminate),
            };
            for (int bits = 0; bits < 64; bits++)
            {
                int b = bits & 1, l = (bits >> 1) & 1, d = (bits >> 2) & 1, i = (bits >> 3) & 1, u = (bits >> 4) & 1, r = (bits >> 5) & 1;
                for (int f = 0; f < folds.Length; f++)
                    yield return new object[] { b, l, d, i, u, r, folds[f].Truncation, folds[f].Indeterminate };
            }
        }

        [Theory]
        [MemberData(nameof(StoppedCases))]
        public void A_stopped_walk_is_never_described_as_a_whole_log_check(
            int broken, int link, int dup, int indet, int unver, int restart, string? truncation, string? anchorIndet)
        {
            var result = Result(broken, link, dup, indet, unver, restart, Stop);
            var (status, detail) = AuditLogService.FoldWithAnchorFindings(result, truncation, anchorIndet);
            var label = AuditLogService.StatusLabelFor(status);
            var text = AuditLogService.ComposeComplianceText(label, detail, result);

            // The ladder: an incomplete walk may not claim a verdict below Unreadable.
            Assert.Contains(status, new[]
            {
                AuditLogService.ChainVerificationStatus.Broken,
                AuditLogService.ChainVerificationStatus.Indeterminate,
                AuditLogService.ChainVerificationStatus.Unreadable,
            });

            // N1: the compliance statement names the extent actually checked.
            Assert.DoesNotContain("full-chain", text);
            Assert.DoesNotContain("every segment", text);
            Assert.DoesNotContain($"all {result.EntryCount}", text, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith($"{label}. Partial verification, run when this document was generated", text);
            Assert.Contains(AuditLogService.PartialScopeSentence, text);
            // The stop itself is said, with the file, the reason and the entries examined, in the detail every
            // surface prints.
            Assert.Contains(Stop, detail);
            Assert.True(detail.Contains("stopped after 5 entries") || detail.Contains("Entries examined: 5") ||
                        detail.Contains("of 5 entries"), "the entries examined are not stated: " + detail);

            // N2: an amber exculpation never rides a worse verdict.
            if (status == AuditLogService.ChainVerificationStatus.Unreadable)
                Assert.Contains(Exculpation, detail);
            else
                Assert.DoesNotContain(Exculpation, detail);
        }

        [Theory]
        [MemberData(nameof(StoppedCases))]
        public void The_exported_report_says_the_walk_stopped(
            int broken, int link, int dup, int indet, int unver, int restart, string? truncation, string? anchorIndet)
        {
            var result = Result(broken, link, dup, indet, unver, restart, Stop);
            var (status, detail) = AuditLogService.FoldWithAnchorFindings(result, truncation, anchorIndet);
            var label = AuditLogService.StatusLabelFor(status);
            var statement = new AuditLogService.ComplianceChainStatement(
                status, label, AuditLogService.ComposeComplianceText(label, detail, result), result.EntryCount, detail, result);

            using var svc = OpenService();
            var report = svc.ComposeChainVerificationReport(statement, "census");

            Assert.Contains($"Stopped early:    could not read {Stop}; entries after that point were not examined", report);
            Assert.Contains("The counts above describe only the entries read before the check stopped.", report);
            Assert.Contains("comes from the stop or from out-of-band evidence, both named in the status detail.)", report);
            Assert.DoesNotContain("still present in the log", report);
            Assert.Contains("  UNREADABLE   - the check could not read part of the log", report);
            // WHERE the row sits (gate F1, 2026-10-16: it was first inserted inside the INDETERMINATE entry, so
            // INDETERMINATE's closing warning printed under UNREADABLE): after INDETERMINATE's last line, before RESTARTED.
            int indeterminateEnd = report.IndexOf("not close it as a key-management event without independent evidence.", StringComparison.Ordinal);
            int unreadable = report.IndexOf("  UNREADABLE   - ", StringComparison.Ordinal);
            int restarted = report.IndexOf("  RESTARTED    - ", StringComparison.Ordinal);
            Assert.True(indeterminateEnd >= 0 && indeterminateEnd < unreadable && unreadable < restarted,
                $"legend order: INDETERMINATE end {indeterminateEnd}, UNREADABLE {unreadable}, RESTARTED {restarted}");
            Assert.DoesNotContain("THIS REPORT MAKES NO CLAIM ABOUT THOSE ENTRIES", report.Substring(unreadable, restarted - unreadable));
        }

        /// <summary>
        /// The enumerator cannot shrink silently (gate F2, 2026-10-16: `bits &lt; 1` kept the census green): every
        /// 0/1 combination of StatusFromWalk's six other inputs x four fold states, and every status a stopped walk
        /// can reach is reached.
        /// </summary>
        [Fact]
        public void The_census_enumerates_every_combination_and_reaches_every_stopped_status()
        {
            var cases = StoppedCases().ToList();
            Assert.Equal(64 * 4, cases.Count);
            var reached = cases
                .Select(c => AuditLogService.StatusFromWalk((int)c[0], (int)c[1], (int)c[2], true, (int)c[3], (int)c[4], (int)c[5]))
                .Distinct().OrderBy(x => x).ToArray();
            Assert.Equal(new[]
            {
                AuditLogService.ChainVerificationStatus.Broken,
                AuditLogService.ChainVerificationStatus.Indeterminate,
                AuditLogService.ChainVerificationStatus.Unreadable,
            }.OrderBy(x => x).ToArray(), reached);
        }

        /// <summary>
        /// The two composers that key on the stop are checked over EVERY status value, reachable or not, so the
        /// premise "a stop only comes with BROKEN, INDETERMINATE or UNREADABLE" carries no weight for them.
        /// </summary>
        [Fact]
        public void The_scope_and_the_report_row_key_on_the_stop_for_every_status_value()
        {
            using var svc = OpenService();
            foreach (var status in Enum.GetValues<AuditLogService.ChainVerificationStatus>())
            {
                var result = Result(0, 0, 0, 0, 0, 0, Stop) with { Status = status };
                var label = AuditLogService.StatusLabelFor(status);
                var text = AuditLogService.ComposeComplianceText(label, "DETAIL", result);
                Assert.Equal(
                    $"{label}. Partial verification, run when this document was generated (2026-10-16 04:00:00Z). " +
                    AuditLogService.PartialScopeSentence + " DETAIL",
                    text.Substring(0, text.IndexOf(" DETAIL", StringComparison.Ordinal) + " DETAIL".Length));

                var report = svc.ComposeChainVerificationReport(
                    new AuditLogService.ComplianceChainStatement(status, label, text, 5, "DETAIL", result), "census");
                Assert.Contains($"Stopped early:    could not read {Stop}", report);
                Assert.DoesNotContain("still present in the log", report);
            }
        }

        /// <summary>The control: a walk that did NOT stop keeps the whole-log wording, so the census above is not vacuous.</summary>
        [Fact]
        public void A_walk_that_did_not_stop_keeps_the_full_chain_wording()
        {
            var result = Result(0, 0, 0, 0, 0, 0, stop: null) with { Intact = true };
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, result.Status);
            var (status, detail) = AuditLogService.FoldWithAnchorFindings(result, null, null);
            var text = AuditLogService.ComposeComplianceText(AuditLogService.StatusLabelFor(status), detail, result);

            Assert.Contains("full-chain verification of all 5 retained entries across every segment", text);
            Assert.DoesNotContain("Partial verification", text);

            using var svc = OpenService();
            var report = svc.ComposeChainVerificationReport(
                new AuditLogService.ComplianceChainStatement(status, "Intact", text, 5, detail, result), "census");
            Assert.Contains("The counts above describe the records still present in the log.", report);
            Assert.DoesNotContain("Stopped early:", report);
        }

        /// <summary>
        /// The N2 shape whole: an Unreadable walk folded to BROKEN by a truncation finding keeps the stop
        /// and the removal, and loses only the exculpation.
        /// </summary>
        [Fact]
        public void An_unreadable_walk_folded_to_broken_keeps_the_stop_and_drops_only_the_exculpation()
        {
            var result = Result(0, 0, 0, 0, 0, 0, Stop);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, result.Status);
            var (status, detail) = AuditLogService.FoldWithAnchorFindings(result, Truncation, null);

            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, status);
            Assert.Equal(
                $"The audit-chain check could not read {Stop}, so it stopped after 5 entries. Those 5 entries were " +
                "checked and none failed. The rest of the log was not checked, so this result makes no claim about it. " +
                "Run the check again. In addition, the out-of-band tail checkpoint does not reconcile with the log: " +
                $"{Truncation}. Entries appear to have been REMOVED — a chain whose surviving entries all verify is " +
                "still not intact.",
                detail);
        }

        /// <summary>
        /// STRUCTURAL: the census above covers every client surface only because every one of them reaches the
        /// verdict text through the fold. This reads the syntax tree of every app .cs file and fails when any
        /// member access <c>.StatusDetail</c> sits outside <c>FoldWithAnchorFindings</c>; a new reader must be
        /// added to the census above, not around it. Razor markup is not parsed: for .razor files this is a
        /// TRIPWIRE on characters, not the guarantee.
        /// </summary>
        [Fact]
        public void Only_the_fold_reads_StatusDetail()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var offenders = new List<string>();
            int filesParsed = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (rel.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/bin/") ||
                    rel.Contains("/obj/") || rel.StartsWith("bin/") || rel.StartsWith("obj/") || rel.StartsWith(".git/"))
                    continue;
                if (path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                {
                    // Tripwire on characters (see the summary).
                    if (File.ReadAllText(path).Contains(".StatusDetail")) offenders.Add(rel + " (razor)");
                    continue;
                }
                if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                filesParsed++;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
                foreach (var access in tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                             .Where(m => m.Name.Identifier.ValueText == "StatusDetail"))
                {
                    var method = access.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                    if (method?.Identifier.ValueText != "FoldWithAnchorFindings")
                        offenders.Add($"{rel}:{access.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
                }
            }

            Assert.True(filesParsed > 100, $"only {filesParsed} .cs files parsed from {root}: the enumerator found the wrong tree");
            Assert.True(offenders.Count == 0, "StatusDetail read outside the fold: " + string.Join(", ", offenders));
        }
    }
}
