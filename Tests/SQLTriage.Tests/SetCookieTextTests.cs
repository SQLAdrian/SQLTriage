/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Unit tests for <see cref="SetCookieText.Describe"/> and the source scan for Set-Cookie failure messages
    /// (lane tests-print-set-cookie-values, 2026-10-21).
    /// <para>
    /// This source scan is a TRIPWIRE: it parses C# syntax trees, but it finds cookie collections by name.
    /// A renamed local can hide from it, and a message built into a local first and then passed to Assert
    /// hides from the <c>string.Join</c> rule; the guarantee is the helper <see cref="SetCookieText.Describe"/>.
    /// </para>
    /// </summary>
    public sealed class SetCookieTextTests
    {
        private static readonly HashSet<string> CollectionPrintingAsserts = new(StringComparer.Ordinal)
        {
            "Empty",
            "NotEmpty",
            "Single",
            "Contains",
            "DoesNotContain",
        };

        private readonly ITestOutputHelper _out;

        public SetCookieTextTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Describe_names_cookies_and_their_state_without_printing_values()
        {
            var setResult = SetCookieText.Describe(new[] { ".SQLTriage.Svc.5150=abc123; path=/; httponly" });
            Assert.Equal(".SQLTriage.Svc.5150 (set)", setResult);
            Assert.DoesNotContain("abc123", setResult, StringComparison.Ordinal);

            var clearedResult = SetCookieText.Describe(new[] { "X=; expires=Thu, 01 Jan 1970 00:00:00 GMT" });
            Assert.Equal("X (cleared)", clearedResult);

            var joined = SetCookieText.Describe(new[]
            {
                ".SQLTriage.Svc.5150=abc123; path=/; httponly",
                "X=; expires=Thu, 01 Jan 1970 00:00:00 GMT",
            });
            Assert.Equal(".SQLTriage.Svc.5150 (set) | X (cleared)", joined);

            Assert.Equal("(none)", SetCookieText.Describe(Array.Empty<string>()));
            Assert.Equal("no-equals-header", SetCookieText.Describe(new[] { "  no-equals-header  " }));
        }

        [Fact]
        public void In_scope_test_files_describe_SetCookie_headers_via_SetCookieText()
        {
            var repoRoot = RawPassedScan.RepoRoot().FullName;
            var testRoot = Path.Combine(repoRoot, "Tests", "SQLTriage.Tests");

            var inScopeFiles = new List<string>();
            var refusals = new List<string>();

            foreach (var path in Directory.EnumerateFiles(testRoot, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
                if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rel, "Tests/SQLTriage.Tests/SetCookieText.cs", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rel, "Tests/SQLTriage.Tests/SetCookieTextTests.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
                var root = tree.GetRoot();
                if (!IsInScope(root))
                    continue;

                inScopeFiles.Add(rel);
                ScanFile(rel, root, refusals);
            }

            foreach (var file in inScopeFiles.OrderBy(f => f, StringComparer.Ordinal))
                _out.WriteLine("IN SCOPE: " + file);

            Assert.NotEmpty(inScopeFiles);

            foreach (var refusal in refusals)
                _out.WriteLine("REFUSED: " + refusal);

            Assert.DoesNotContain(refusals, r => r.StartsWith("Tests/SQLTriage.Tests/LogoutIsPostTests.cs:70:", StringComparison.Ordinal));
            Assert.True(refusals.Count == 0,
                "Test failure messages must describe Set-Cookie headers via SetCookieText.Describe:\n" + string.Join("\n", refusals));
        }

        private static bool IsInScope(SyntaxNode root)
            => root.DescendantTokens().Any(t =>
                (t.IsKind(SyntaxKind.StringLiteralToken) && t.ValueText == "Set-Cookie")
                || (t.IsKind(SyntaxKind.IdentifierToken) && (t.ValueText == "SetCookie" || t.ValueText == "SetCookies")));

        private static void ScanFile(string rel, SyntaxNode root, List<string> refusals)
        {
            var localCookieNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var declarator in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            {
                if (declarator.Initializer?.Value is null)
                    continue;

                var fromCookieSource = declarator.Initializer.Value
                    .DescendantNodesAndSelf()
                    .OfType<InvocationExpressionSyntax>()
                    .Any(inv => InvokedMethodName(inv) is "Absorb" or "SetCookies");

                if (fromCookieSource)
                    localCookieNames.Add(declarator.Identifier.ValueText);
            }

            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (IsStringJoin(invocation) && IsInsideAssertArgumentList(invocation))
                {
                    var hasCookieArg = invocation.ArgumentList.Arguments.Any(arg =>
                        arg.Expression.DescendantNodesAndSelf().Any(node =>
                            (node is IdentifierNameSyntax id && IsCookieName(id.Identifier.ValueText, localCookieNames))
                            || (node is MemberAccessExpressionSyntax ma && IsCookieName(ma.Name.Identifier.ValueText, localCookieNames))));

                    if (hasCookieArg)
                        refusals.Add(FormatRefusal(rel, invocation));
                }

                if (IsCollectionPrintingAssert(invocation) && invocation.ArgumentList.Arguments.Count > 0)
                {
                    var firstArg = invocation.ArgumentList.Arguments[0].Expression;
                    var firstIsCookie = (firstArg is IdentifierNameSyntax id && IsCookieName(id.Identifier.ValueText, localCookieNames))
                                        || (firstArg is MemberAccessExpressionSyntax ma && IsCookieName(ma.Name.Identifier.ValueText, localCookieNames));

                    if (firstIsCookie)
                        refusals.Add(FormatRefusal(rel, invocation));
                }
            }
        }

        private static bool IsCookieName(string name, IReadOnlySet<string> localCookieNames)
        {
            if (string.Equals(name, nameof(SetCookieText), StringComparison.OrdinalIgnoreCase))
                return false;

            return name.Contains("ookie", StringComparison.OrdinalIgnoreCase)
                   || localCookieNames.Contains(name);
        }

        private static string? InvokedMethodName(InvocationExpressionSyntax invocation)
            => invocation.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => null,
            };

        private static bool IsStringJoin(InvocationExpressionSyntax invocation)
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax ma || ma.Name.Identifier.ValueText != "Join")
                return false;

            return ma.Expression switch
            {
                PredefinedTypeSyntax pt => pt.Keyword.IsKind(SyntaxKind.StringKeyword),
                IdentifierNameSyntax id => id.Identifier.ValueText is "string" or "String",
                MemberAccessExpressionSyntax q => q.Name.Identifier.ValueText is "string" or "String",
                _ => false,
            };
        }

        private static bool IsInsideAssertArgumentList(SyntaxNode node)
            => node.Ancestors().OfType<ArgumentListSyntax>().Any(argList =>
                argList.Parent is InvocationExpressionSyntax inv && IsAssertInvocation(inv));

        private static bool IsAssertInvocation(InvocationExpressionSyntax invocation)
            => invocation.Expression is MemberAccessExpressionSyntax ma
               && ma.Expression is IdentifierNameSyntax { Identifier.ValueText: "Assert" };

        private static bool IsCollectionPrintingAssert(InvocationExpressionSyntax invocation)
            => invocation.Expression is MemberAccessExpressionSyntax ma
               && ma.Expression is IdentifierNameSyntax { Identifier.ValueText: "Assert" }
               && CollectionPrintingAsserts.Contains(ma.Name.Identifier.ValueText);

        private static string FormatRefusal(string rel, SyntaxNode node)
        {
            var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var stmt = (SyntaxNode?)node.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault() ?? node;
            return $"{rel}:{line}: {stmt.ToString().Trim()}";
        }
    }
}
