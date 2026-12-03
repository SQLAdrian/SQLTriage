/* In the name of God, the Merciful, the Compassionate */

// ── TRIPWIRE, NOT THE GUARD (lane service-first-u8-stage4b, B5) ─────────────────────────────────────────────
//
// This counts CHARACTERS: lines in the repo's *.razor files carrying type="password" (or type='password').
// A character scan is defeated by formatting and proves nothing structural; it exists only to make a NEW password
// input impossible to add silently, by going red and sending the author to the real guard,
// SecretInputPageCensusTests (which reads IL and decides which pages must carry [CarriesSecretInput]).

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SecretInputPageTripwireTests
    {
        private const int ExpectedLines = 36;
        private const int ExpectedFiles = 6;

        private static readonly Regex PasswordType = new("type\\s*=\\s*[\"']password[\"']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly ITestOutputHelper _out;

        public SecretInputPageTripwireTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void The_password_input_count_has_not_moved()
        {
            var root = RawPassedScan.RepoRoot();
            var skip = new[] { "bin", "obj", ".git", "node_modules" };
            var files = Directory.EnumerateFiles(root.FullName, "*.razor", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(root.FullName, f)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(seg => skip.Contains(seg, StringComparer.OrdinalIgnoreCase)))
                .Select(f => (File: Path.GetRelativePath(root.FullName, f), Lines: File.ReadLines(f).Count(l => PasswordType.IsMatch(l))))
                .Where(x => x.Lines > 0)
                .OrderBy(x => x.File, StringComparer.Ordinal)
                .ToList();

            foreach (var f in files) _out.WriteLine($"{f.Lines,3}  {f.File}");
            var lines = files.Sum(f => f.Lines);
            _out.WriteLine($"TOTAL: {lines} line(s) in {files.Count} file(s)");

            Assert.True(lines == ExpectedLines && files.Count == ExpectedFiles,
                $"The type=\"password\" count moved: {lines} line(s) in {files.Count} file(s), pinned {ExpectedLines} in "
                + $"{ExpectedFiles}. This is a TRIPWIRE: re-run the IL census SecretInputPageCensusTests, mark every page "
                + "that now reaches a password input with [CarriesSecretInput] (or remove a stale mark), and only then "
                + "update the two numbers here.");
        }
    }
}
