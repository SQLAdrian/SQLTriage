/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8p's behaviour proof (lane service-first-u8-stage2, ruling R1 / critic B-09). DiagnosticScriptRunner split on
    /// its own regex <c>^\s*GO\s*$</c> until 2026-10-10; it now calls <see cref="SqlGoBatchSplitter"/>. For every shipped
    /// .sql file under scripts/ and BPScripts/ (the Full Diagnostics scripts and the Best Practice / Ola scripts), the
    /// trimmed non-empty batches of the shared splitter must equal those of the retired regex, kept as a literal in this
    /// TEST only. The two patterns differ only on a <c>GO -- comment</c> line and in leftover whitespace; a shipped file
    /// that ever grows one of those turns this red and somebody must look.
    /// </summary>
    public class SqlGoBatchSplitterParityTests
    {
        private readonly ITestOutputHelper _out;
        public SqlGoBatchSplitterParityTests(ITestOutputHelper output) => _out = output;

        private const string RetiredRunnerRegex = @"^\s*GO\s*$";

        [Fact]
        public void Shipped_scripts_split_identically()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var files = new[] { "scripts", "BPScripts" }
                .SelectMany(d => Directory.GetFiles(Path.Combine(root, d), "*.sql"))
                .OrderBy(f => f, System.StringComparer.Ordinal)
                .ToList();
            files.Should().Contain(f => Path.GetFileName(f) == "SQLDBA.ORG.sp_triage.sql").And
                .Contain(f => Path.GetFileName(f) == "01. MaintenanceSolution.sql", "liveness: the shipped scripts must be found");

            foreach (var f in files)
            {
                var text = File.ReadAllText(f);   // as the runner reads it (BOM stripped)
                var shared = SqlGoBatchSplitter.Split(text).Select(b => b.Trim()).Where(b => b.Length > 0).ToList();
                var retired = Regex.Split(text, RetiredRunnerRegex, RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Select(b => b.Trim()).Where(b => b.Length > 0).ToList();
                _out.WriteLine($"{Path.GetRelativePath(root, f)}: shared={shared.Count} retired={retired.Count}");
                shared.Should().Equal(retired, $"{Path.GetFileName(f)} must split into the same batches with the shared splitter");
            }
        }
    }
}
