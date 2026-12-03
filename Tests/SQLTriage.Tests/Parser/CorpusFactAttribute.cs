/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using Xunit;

namespace SQLTriage.Tests.Parser
{
    /// <summary>
    /// A <see cref="FactAttribute"/> for the integration tests that read the EXTERNAL check corpus
    /// (the corpus repository's <c>corpus-v2/checks</c> folder). The folder is NAMED by the
    /// environment variable <see cref="EnvVar"/>. Unset or blank, the test is reported
    /// <b>SKIPPED</b> with a reason naming the variable - computed at discovery time, the
    /// <see cref="LiveFactAttribute"/> shape, because xunit 2.5.3 has no runtime skip. Set, the test
    /// RUNS, and a folder that is missing or holds no <c>*.md</c> FAILS it (<see cref="RequireCorpusChecks"/>).
    ///
    /// <para>WHY. Until 2026-09-22 these tests did <c>if (corpus is null) return;</c>, which reports
    /// PASSED on a box with no corpus: a pass over nothing, folded into every "suite green" claim.
    /// Absent is never a pass. The corpus is a different repository, so on a client or CI box its
    /// absence is expected, and the honest verdict is SKIPPED, not FAILED.</para>
    ///
    /// <para>WHY A VARIABLE, NOT A SEARCH (2026-10-16, lane corpus-integration-test-names-its-corpus).
    /// Until then the attribute walked up 10 folders from the test binary looking for a sibling
    /// <c>corpus-ag/corpus-v2/checks</c>. <c>corpus-ag</c> stopped being the canonical corpus on
    /// 2026-09-29 (a detached worktree from then on), and once a disk cull removed it both tests SKIPPED silently on every
    /// lane-check and landing: the drift canary stopped and nothing said so. A walk finds "whatever
    /// folder is there"; a named folder either is the corpus or fails loudly. Walks up from the test
    /// binary are now policed by <c>ShippedConfigResolutionCensusTests.NotRepoSourceWalks</c>.
    /// The dev box's tools/workflows/landing-run.sh and lane-check.ps1 set the variable to the
    /// canonical checkout when it is unset.</para>
    ///
    /// <para>⚠ THE ATTRIBUTE IS NOT THE WHOLE GUARD. Each body also gets its folder from
    /// <see cref="RequireCorpusChecks"/>, which FAILS when the variable is blank, the folder is
    /// missing or it holds no check, so that if this attribute is ever weakened or removed the body
    /// FAILS rather than passing. This constructor assigns <c>Skip</c> itself, so
    /// <c>LiveHarnessArmingIlCensusTests</c> recognises it as a skip-computing attribute.</para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class CorpusFactAttribute : FactAttribute
    {
        /// <summary>Names the corpus <c>corpus-v2/checks</c> folder. Shared with
        /// Gated/ChangePlanLiveHarnessTests and Gated/ReportBundleLiveSmokeTests.</summary>
        public const string EnvVar = "SQLTRIAGE_CORPUS_CHECKS";

        public CorpusFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar)))
                Skip = EnvVar + " is not set: name the corpus corpus-v2/checks folder to run the "
                    + "external-corpus tests (tools/workflows/landing-run.sh and lane-check.ps1 set it "
                    + "on the dev box).";
        }

        /// <summary>
        /// The corpus folder named by <see cref="EnvVar"/>. FAILS the calling test (an xunit assert,
        /// so the runner reports FAILED, not an error) when the variable is blank, the folder does not
        /// exist, or it holds no <c>*.md</c>; each message names the variable and the value it read.
        /// </summary>
        internal static string RequireCorpusChecks()
        {
            var folder = Environment.GetEnvironmentVariable(EnvVar);
            Assert.True(!string.IsNullOrWhiteSpace(folder),
                EnvVar + " is blank inside a [CorpusFact] body: the attribute should have skipped this "
                + "test, so it has been weakened or removed.");
            Assert.True(Directory.Exists(folder),
                EnvVar + "=" + folder + ": that folder does not exist. Name the corpus corpus-v2/checks folder.");
            Assert.True(Directory.GetFiles(folder!, "*.md").Length > 0,
                EnvVar + "=" + folder + ": that folder holds no *.md check. Name the corpus corpus-v2/checks folder.");
            return folder!;
        }
    }
}
