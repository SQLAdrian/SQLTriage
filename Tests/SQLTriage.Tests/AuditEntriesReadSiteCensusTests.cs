/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT: every caller of the audit-log entry reader learns whether the read was complete. A
    /// segment (or the folder) the reader could not read is reported as "could not read", never as an
    /// empty list, a missing row or an older value. Lane audit-bundle-event-total (2026-10-19) held the
    /// client-visible counts to <c>AuditLogService.ReadEntries</c> and allow-listed four silent
    /// <c>GetEntries</c> calls; lane bundle-audit-log-unread-segments (M2, 2026-10-26) moved those four
    /// to ReadEntries and DELETED GetEntries. So this census now guards that a silent reader does not
    /// come back:
    /// <list type="number">
    /// <item><c>AuditLogService</c> declares no method named <c>GetEntries</c> (syntax tree of
    /// <c>Data/AuditLogService.cs</c>).</item>
    /// <item>No app .cs file calls a <c>GetEntries</c> with arguments (the zero-argument
    /// <c>ServiceCatalog.GetEntries()</c> is told apart by its argument count only: syntax cannot see the
    /// RECEIVER TYPE, so a future zero-argument audit overload would slip past this half).</item>
    /// <item>No app .cs file takes <c>.Entries</c> straight off a <c>ReadEntries(...)</c> call, which is
    /// a silent reader written inline: it drops <c>Complete</c> and the unread list at the call.</item>
    /// </list>
    /// The three .cs halves read STRUCTURE (Roslyn). The .razor half is a TRIPWIRE on characters, not
    /// the guarantee: the C# Razor generates is not on disk, so a .razor file is matched for
    /// <c>GetEntries(</c> followed by an argument, and for <c>ReadEntries(...).Entries</c> on one line. A
    /// call split across lines, or reached through a helper, is invisible to it.
    /// </summary>
    public class AuditEntriesReadSiteCensusTests
    {
        private static readonly Regex RazorGetEntriesWithArgs = new(@"\bGetEntries\(\s*[^\s)]", RegexOptions.Compiled);
        private static readonly Regex RazorReadEntriesDotEntries = new(@"\bReadEntries\([^;\r\n]*\)\s*\.Entries\b", RegexOptions.Compiled);

        [Fact]
        public void No_silent_audit_entry_reader_exists_or_is_called()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var offenders = new List<string>();
            var readEntriesFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int filesParsed = 0;
            bool auditServiceParsed = false;

            foreach (var path in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (rel.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/bin/") ||
                    rel.Contains("/obj/") || rel.StartsWith("bin/") || rel.StartsWith("obj/") || rel.StartsWith(".git/"))
                    continue;

                if (path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                {
                    // Tripwire on characters (see the summary).
                    var text = File.ReadAllText(path);
                    if (RazorGetEntriesWithArgs.IsMatch(text)) offenders.Add(rel + " (razor: GetEntries with arguments)");
                    if (RazorReadEntriesDotEntries.IsMatch(text)) offenders.Add(rel + " (razor: .Entries straight off ReadEntries)");
                    if (text.Contains("ReadEntries(", StringComparison.Ordinal)) readEntriesFiles.Add(rel);
                    continue;
                }
                if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;

                filesParsed++;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
                var treeRoot = tree.GetRoot();

                if (rel == "Data/AuditLogService.cs")
                {
                    var svc = treeRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                                      .SingleOrDefault(c => c.Identifier.ValueText == "AuditLogService");
                    Assert.NotNull(svc);
                    auditServiceParsed = true;
                    // The haystack before the needle: the reader this census guards is declared here.
                    Assert.Contains(svc!.Members.OfType<MethodDeclarationSyntax>(), m => m.Identifier.ValueText == "ReadEntries");
                    foreach (var m in svc.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == "GetEntries"))
                        offenders.Add($"{rel}:{Line(m)} declares AuditLogService.GetEntries again");
                }

                foreach (var id in treeRoot.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    var name = id.Identifier.ValueText;
                    if (name != "GetEntries" && name != "ReadEntries") continue;

                    var invocation = InvocationOf(id);
                    // ServiceCatalog.GetEntries() takes no arguments; the audit reader always takes a window.
                    if (invocation != null && invocation.ArgumentList.Arguments.Count == 0) continue;

                    var method = id.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText
                                 ?? "(outside any method)";
                    if (name == "GetEntries")
                    {
                        offenders.Add($"{rel}:{Line(id)} in {method} (GetEntries with arguments)");
                        continue;
                    }

                    readEntriesFiles.Add(rel);
                    if (invocation?.Parent is MemberAccessExpressionSyntax dot && dot.Expression == invocation &&
                        dot.Name.Identifier.ValueText == "Entries")
                        offenders.Add($"{rel}:{Line(id)} in {method} (.Entries straight off ReadEntries)");
                }
            }

            Assert.True(filesParsed > 100, $"only {filesParsed} .cs files parsed from {root}: the enumerator found the wrong tree");
            Assert.True(auditServiceParsed, "Data/AuditLogService.cs was not parsed: the census is not looking at the reader");

            // The instrument sees the reader at the sites it guards: the client-visible counts (two in the
            // bundle service), the remediation history and the pending-verification list.
            foreach (var site in new[]
                     {
                         "Data/Services/ReportBundleService.cs", "Data/Services/ApiEndpoints.cs", "Pages/AuditLogViewer.razor",
                         "Data/AuditLogService.cs", "Data/Services/Remediation/DeferredVerificationService.cs",
                     })
                Assert.True(readEntriesFiles.Contains(site), $"no ReadEntries call seen in {site}: the census is not looking at the sites it guards");

            Assert.True(offenders.Count == 0,
                "a silent audit reader drops the segments it could not read, so an unread segment reads as an empty " +
                "list, a missing row or an older value. Call ReadEntries, keep the result, and decide on Complete. " +
                "Offenders: " + string.Join(", ", offenders));
        }

        private static int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        /// <summary>The invocation whose callee is <paramref name="id"/>, or null for a method group,
        /// a nameof argument or any other non-call reference.</summary>
        private static InvocationExpressionSyntax? InvocationOf(IdentifierNameSyntax id)
        {
            if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id &&
                ma.Parent is InvocationExpressionSyntax viaMember && viaMember.Expression == ma)
                return viaMember;
            if (id.Parent is MemberBindingExpressionSyntax mb && mb.Name == id &&
                mb.Parent is InvocationExpressionSyntax viaBinding && viaBinding.Expression == mb)
                return viaBinding;
            if (id.Parent is InvocationExpressionSyntax direct && direct.Expression == id)
                return direct;
            return null;
        }
    }
}
