/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// enough to skip comments and [names], then reports any @name spelled two ways, in code or inside a string literal, in
    /// a shipped script (every file in the release footprint). On a case-sensitive SERVER such a pair is two variables, and
    /// one of them is undeclared (Msg 137). It over-reports, because a FOR XML alias such as 'Database/@name' is also matched;
    /// that is why one such alias was aligned in stpChecklist_Seguranca rather than exempted (lane
    /// bundle-client-reported-sqltriage-bugs). It says nothing about what a case-sensitive server would do with anything else.
    /// </summary>
    public class ShippedScriptVariableCaseCensusTests
    {
        /// <summary>Files allowed to hold pairs, by footprint key, with the reason. None of them is a Full Diagnostics script.</summary>
        internal static readonly Dictionary<string, string> Exempt = new(StringComparer.OrdinalIgnoreCase)
        {
            ["BPScripts/01. MaintenanceSolution.sql"] = "vendored (Ola Hallengren): never edited here; a Best Practice script, not a Full Diagnostics one",
            ["BPScripts/Install-All-Scripts.sql"] = "vendored (First Responder Kit installer): never edited here; a Best Practice script, not a Full Diagnostics one",
            ["BPScripts/availibility group job step script replica check.sql"] = "a Best Practice script, not a Full Diagnostics one; its one pair (@database_user_name) is reported at lane close, not changed by this lane",
        };

        private static readonly Regex Variable = new(@"@@?[A-Za-z_#$][\w#$@]*", RegexOptions.CultureInvariant);
        private static readonly Regex VariableInLiteral = new(@"(?<![@\w])@[A-Za-z_]\w*", RegexOptions.CultureInvariant);

        private readonly ITestOutputHelper _out;
        public ShippedScriptVariableCaseCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>Every spelling of every variable, in code and in string literals. @@ globals are not variables.</summary>
        internal static IEnumerable<string> Spellings(string sql)
        {
            var i = 0;
            var n = sql.Length;
            while (i < n)
            {
                var c = sql[i];
                if (c == '-' && i + 1 < n && sql[i + 1] == '-')
                {
                    var end = sql.IndexOf('\n', i);
                    i = end < 0 ? n : end;
                }
                else if (c == '/' && i + 1 < n && sql[i + 1] == '*')
                {
                    var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 2;
                }
                else if (c == '[')
                {
                    var end = sql.IndexOf(']', i);
                    i = end < 0 ? n : end + 1;
                }
                else if (c == '\'')
                {
                    var j = i + 1;
                    while (true)
                    {
                        var k = sql.IndexOf('\'', j);
                        if (k < 0) { j = n; break; }
                        if (k + 1 < n && sql[k + 1] == '\'') { j = k + 2; continue; }
                        j = k;
                        break;
                    }
                    foreach (Match m in VariableInLiteral.Matches(sql[(i + 1)..Math.Min(j, n)])) yield return m.Value;
                    i = j + 1;
                }
                else if (c == '@')
                {
                    var m = Variable.Match(sql, i);
                    if (m.Success && m.Index == i)
                    {
                        if (!m.Value.StartsWith("@@", StringComparison.Ordinal)) yield return m.Value;
                        i += m.Length;
                    }
                    else i++;
                }
                else i++;
            }
        }

        internal static List<string> PairsIn(string sql) =>
            Spellings(sql).Distinct(StringComparer.Ordinal).GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => string.Join("/", g.OrderBy(x => x, StringComparer.Ordinal))).ToList();

        [Fact]
        public void No_shipped_script_spells_a_variable_two_ways()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var keys = RawDiagnosticsFootprint.Files.Keys.ToList();
            Assert.Contains(keys, k => k.Contains("sp_triage", StringComparison.OrdinalIgnoreCase));
            var offenders = new List<string>();
            var stale = new List<string>(Exempt.Keys);
            foreach (var key in keys)
            {
                var path = Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(path), "footprint names a file the tree does not have: " + key);
                var pairs = PairsIn(File.ReadAllText(path));
                _out.WriteLine($"{key}: {pairs.Count} pairs {string.Join(", ", pairs.Take(5))}");
                if (pairs.Count == 0) continue;
                if (Exempt.ContainsKey(key)) stale.Remove(key);
                else offenders.Add($"{key}: {string.Join(", ", pairs)}");
            }
            Assert.True(offenders.Count == 0, "variables spelled two ways: " + string.Join("; ", offenders));
            Assert.True(stale.Count == 0, "exempt files with no pair left (remove them): " + string.Join("; ", stale));
        }

        [Theory]
        [InlineData("DECLARE @a INT; SET @A = 1;", 1)]
        [InlineData("EXEC sp_executesql N'SELECT @x', N'@X INT', @x = 1;", 1)]
        [InlineData("-- @A\nDECLARE @a INT; /* @A */ SELECT [@A] FROM t;", 0)]
        [InlineData("SELECT @@VERSION, @@version;", 0)]
        [InlineData("DECLARE @a INT; SELECT @a;", 0)]
        public void The_tokeniser_finds_pairs_in_code_and_literals_and_skips_comments_and_names(string sql, int expected) =>
            Assert.Equal(expected, PairsIn(sql).Count);
    }
}
