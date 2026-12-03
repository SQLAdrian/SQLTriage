/* In the name of God, the Merciful, the Compassionate */

// -- special-alerts-escalation-parity (2026-09-11): the census, and why it is shaped this way -----
//
// THE INVARIANT: every evaluation path that can fire an alert must evaluate escalation for that
// alert. Until this lane, one of the two firing paths did. The behavioural tests in
// SpecialAlertEscalationTests pin TODAY'S two paths; this file is what stops a THIRD path shipping
// without escalation, because a behavioural test can only ever cover a path someone remembered to
// write a test for.
//
// ⚠ THE TRAP THIS FILE DELIBERATELY AVOIDS. There is an existing census in this suite -
// SpecialAlertFireIsVisibleTests.EverySiteThatSetsANewActiveState_alsoEmitsTheFireLine - built on an
// `_activeStates[...] =` ASSIGNMENT regex. For its own question (does every NEW state log a fire
// line?) that is the right enumerator, because the fire line is written on first fire only. It is
// the WRONG enumerator for escalation, which is decided on RE-FIRE, in a branch that assigns
// nothing. Copying that shape here would have produced a green test that never looks at the branch
// that decides. So this census enumerates METHODS, not lines: whichever branch inside a firing
// method takes the decision, the method must contain the call.
//
// AND IT IS DERIVED FROM THE CODE, NOT FROM A COUNT. Nothing here pins "there are N sites". A count
// measures the pattern; it goes green the day the pattern stops matching. Every assertion below
// names the method it is unhappy about, and the non-vacuity guard fails loudly if the parser stops
// recognising the two paths we know exist.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests
{
    public class EscalationParityCensusTests
    {
        /// <summary>The one shared callee every firing path must reach.</summary>
        private const string EscalationCallee = "ApplyEscalationForFiringCycle(";

        // -- 1. THE CENSUS ------------------------------------------------------------

        /// <summary>
        /// THE PIN THAT WOULD HAVE CAUGHT THE ORIGINAL DEFECT. Every method under <c>Data/</c> that
        /// can fire an alert must call <see cref="EscalationCallee"/>.
        ///
        /// <para><b>How a firing path is recognised, from the code.</b> Two mechanical signals,
        /// unioned, both read off the source with comments stripped so no doc-comment prose can
        /// create or hide a match:</para>
        /// <list type="bullet">
        /// <item><c>LogAlertFired(</c> - the one place the "Alert fired" line is written, by that
        ///   helper's own doc contract.</item>
        /// <item><c>_activeStates[...] =</c> - the creation of an active alert state.</item>
        /// </list>
        ///
        /// <para><b>What this census does NOT cover, stated rather than left to be discovered.</b>
        /// A firing path that neither logs a fire line nor creates an <c>_activeStates</c> entry is
        /// invisible to both signals. The one such thing this repository had, the legacy
        /// <c>AlertingService.EvaluateAlerts</c> engine, was DELETED by lane service-first-U3 (A6 a), and
        /// <see cref="LegacyEvaluateAlerts_isGone"/> pins its absence. If that test goes red, this one has a
        /// hole and the legacy path must be brought inside.</para>
        /// </summary>
        [Fact]
        public void EveryFiringPathEvaluatesEscalation()
        {
            var firing = new List<SourceMethod>();

            foreach (var file in DataSourceFiles())
                foreach (var m in MethodsIn(file))
                    if (CanFireAnAlert(m))
                        firing.Add(m);

            // NON-VACUITY, and it is not a count pinned from a regex: these two methods exist and
            // this parser must be able to see them. If the extractor drifts, this fails HERE with a
            // list of what it did find, rather than passing on an empty census.
            var names = firing.Select(m => m.Name).ToList();
            Assert.True(
                names.Contains("EvaluateSpecialAlertAsync") && names.Contains("ApplyObservedValueAsync"),
                "the census did not recognise the two known firing paths (EvaluateSpecialAlertAsync, "
                + "ApplyObservedValueAsync). It found: "
                + (names.Count == 0 ? "nothing at all" : string.Join(", ", names))
                + ". That is a parser failure, and a parser failure here is a SILENT hole, not a pass.");

            var missing = firing
                .Where(m => !m.Code.Contains(EscalationCallee, StringComparison.Ordinal))
                .Select(m => $"{m.File}:{m.Line} {m.Name}")
                .ToList();

            Assert.True(missing.Count == 0,
                "these methods can fire an alert and never evaluate escalation for it, which is the "
                + "exact defect special-alerts-escalation-parity closed:\n  "
                + string.Join("\n  ", missing)
                + "\n\nThe fix is to call " + EscalationCallee + "alert, stateKey, serverName) from "
                + "the breaching arm, OUTSIDE the new-vs-re-fire branch - not to add this method to "
                + "an exclusion list.");
        }

        // -- 2. THE LEGACY ENGINE IS GONE ----------------------------------------------

        /// <summary>
        /// T18 (lane service-first-U3, INV-D0, A6 a). <c>AlertingService.EvaluateAlerts</c> evaluated thresholds and handed
        /// notifications to the real channel dispatcher with no escalation and no send rule of any kind. It had no caller,
        /// and it is now deleted rather than kept out of scope: a method that exists can gain a caller. Reflection over the
        /// compiled type, so a comment or a string cannot make this pass or fail. NotifyPolicyCensusTests item (2) holds the
        /// same over every product type.
        /// </summary>
        [Fact]
        public void LegacyEvaluateAlerts_isGone()
        {
            var found = typeof(SQLTriage.Data.AlertingService)
                .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Any(m => m.Name == "EvaluateAlerts");
            Assert.False(found, "AlertingService.EvaluateAlerts exists again: a second alert-firing path with no escalation "
                + "and no send rule. The engine (AlertEvaluationService) is the only firing path.");
        }

        // -- source extraction ---------------------------------------------------------

        private sealed record SourceMethod(string File, string Name, int Line, string Code);

        private static readonly Regex ActiveStateAssignment =
            new(@"_activeStates\[[^\]]+\]\s*=(?!=)", RegexOptions.Compiled);

        /// <summary>
        /// A method can fire an alert if its CODE (comments already stripped) writes the fire line or
        /// creates an active alert state. The declaration line is excluded so
        /// <c>LogAlertFired</c>'s own declaration is not mistaken for a firing path.
        /// </summary>
        private static bool CanFireAnAlert(SourceMethod m)
        {
            var body = m.Code.Contains('\n')
                ? m.Code.Substring(m.Code.IndexOf('\n') + 1)
                : string.Empty;
            return body.Contains("LogAlertFired(", StringComparison.Ordinal)
                || ActiveStateAssignment.IsMatch(body);
        }

        /// <summary>
        /// Splits a source file into member regions. A region runs from one member declaration to the
        /// next, which is enough for this census and needs no brace matching - and brace matching is
        /// what would break here, because this codebase's log templates and SQL literals are full of
        /// braces inside strings.
        ///
        /// <para>A declaration line is one that begins with an access modifier, contains a '(', and
        /// whose '(' comes before any '=' - which admits methods, constructors and expression-bodied
        /// members, and excludes fields initialised with <c>= new(...)</c> and expression-bodied
        /// properties, which carry no '(' before the '='.</para>
        /// </summary>
        private static List<SourceMethod> MethodsIn(FileInfo file)
        {
            var lines = StripComments(File.ReadAllText(file.FullName)).Replace("\r\n", "\n").Split('\n');
            var decls = new List<(int Index, string Name)>();

            for (var i = 0; i < lines.Length; i++)
            {
                var name = DeclaredMemberName(lines[i]);
                if (name != null) decls.Add((i, name));
            }

            var rel = Relative(file);
            var result = new List<SourceMethod>();
            for (var d = 0; d < decls.Count; d++)
            {
                var start = decls[d].Index;
                var end = d + 1 < decls.Count ? decls[d + 1].Index : lines.Length;
                result.Add(new SourceMethod(rel, decls[d].Name, start + 1,
                    string.Join("\n", lines.Skip(start).Take(end - start))));
            }
            return result;
        }

        private static readonly Regex Declaration = new(
            @"^\s*(?:public|private|protected|internal)\s+[^;=]*?\b([A-Za-z_]\w*)\s*(?:<[^>()]*>)?\s*\(",
            RegexOptions.Compiled);

        private static string? DeclaredMemberName(string line)
        {
            var m = Declaration.Match(line);
            if (!m.Success) return null;

            // A field initialiser (`private readonly X _x = new(...)`) puts '=' before '('.
            var paren = line.IndexOf('(');
            var equals = line.IndexOf('=');
            if (equals >= 0 && equals < paren) return null;

            return m.Groups[1].Value;
        }

        /// <summary>
        /// Removes line comments and block comments so the census reads CODE. Prose about a pattern
        /// must never be able to satisfy - or to hide - a census of that pattern; this file's own
        /// header would otherwise match half of it.
        /// </summary>
        private static string StripComments(string src)
        {
            var withoutBlocks = Regex.Replace(src, @"/\*.*?\*/", "", RegexOptions.Singleline);
            var kept = withoutBlocks
                .Replace("\r\n", "\n")
                .Split('\n')
                .Select(l => l.TrimStart().StartsWith("//", StringComparison.Ordinal) ? "" : l);
            return string.Join("\n", kept);
        }

        private static IEnumerable<FileInfo> DataSourceFiles() =>
            SourceFilesUnder(new DirectoryInfo(Path.Combine(RepoRoot().FullName, "Data")), "*.cs");

        /// <summary>Every shipped source file: the whole repository except the test tree.</summary>
        private static IEnumerable<FileInfo> ProductSourceFiles() =>
            SourceFilesUnder(RepoRoot(), "*.cs")
                .Concat(SourceFilesUnder(RepoRoot(), "*.razor"))
                .Where(f => !f.FullName.Replace('\\', '/')
                    .Contains("/Tests/", StringComparison.OrdinalIgnoreCase));

        private static IEnumerable<FileInfo> SourceFilesUnder(DirectoryInfo root, string pattern) =>
            root.EnumerateFiles(pattern, SearchOption.AllDirectories)
                .Where(f => !f.FullName.Replace('\\', '/').Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                .Where(f => !f.FullName.Replace('\\', '/').Contains("/obj/", StringComparison.OrdinalIgnoreCase));

        private static DirectoryInfo RepoRoot() => RawPassedScan.RepoRoot();

        private static string Relative(FileInfo f) =>
            f.FullName.Substring(RepoRoot().FullName.Length).TrimStart('\\', '/').Replace('\\', '/');
    }
}
