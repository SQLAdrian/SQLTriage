/* In the name of God, the Merciful, the Compassionate */

// ── INV-8f widened: every page that renders a password input is marked (STRUCTURE: IL) ─────────────────────
//
// Lane service-first-u8-stage4b (B5, C4B-07). Reads the PRODUCT assembly's IL through SessionSafetyAnalyzer.Decode
// (the test project has no Roslyn): instructions, resolved method tokens and string tokens, not characters. So the
// set of pages is derived FROM THE CODE of whichever profile was built (full: 5 pages at 5ce0a4fe; community: 3,
// because PortalStatus and AlertingConfig are compiled out) and is never a pinned count.
//
// A component "renders a password input directly" when a method of the component type, or of a type nested in it
// (Razor's RenderFragment lambdas and display classes), EITHER loads the exact string literal `password` (ordinal)
// and calls RenderTreeBuilder.AddAttribute, OR loads a literal containing type="password" / type='password'
// (ordinal-ignore-case) and calls RenderTreeBuilder.AddMarkupContent (an element with only static attributes is
// compiled into a markup string; C4B-07 a). It "renders one" when that holds for it or for any component it opens
// through RenderTreeBuilder.OpenComponent<T>, transitively (so Onboarding and Settings reach AdminGuard's form).
//
// Facts: (1) per profile, the set of routable pages (RouteAttribute) that render a password input EQUALS the set
// carrying [CarriesSecretInput], both directions (no unmarked page, no stale mark). (2) The shell MainLayout
// renders outside the per-page refusal, so its closure must render NO password input (C4B-07 b); RouteView is a
// framework type, so the page a route resolves to is not an edge of the closure. (3) MainLayout opens
// SecretEntryGate and never RouteView itself (the one refusal place is wired). LIMITS, stated: a component opened
// through the non-generic OpenComponent(int, Type), through DynamicComponent, or (a GENERIC component) through
// the __Blazor TypeInference helper Razor emits outside the component type is not an edge; a password input
// rendered by a component from ANOTHER assembly (e.g. a Radzen password control) is not seen, and none is used
// today (SecretInputPageTripwireTests counts the literal shape). Asserts SETS only.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    // Lane service-first-u8-stage4b (2026-10-14, C4B-03): IL reads that assert sets only.
    [PinsNoProductNumber("asserts that the set of routable pages reaching a password input equals the set carrying [CarriesSecretInput], "
        + "both directions, read from IL; that the shell closure reaches none and opens SecretEntryGate, never RouteView "
        + "(presences and emptiness); pins no number about the product; every page it prints is information.")]
    public sealed class SecretInputPageCensusTests
    {
        private readonly ITestOutputHelper _out;

        public SecretInputPageCensusTests(ITestOutputHelper output) => _out = output;

        private static Assembly App => typeof(SecretEntryPolicy).Assembly;

        private sealed class Node
        {
            internal bool Direct;
            internal readonly List<string> Evidence = new();
            internal readonly HashSet<Type> Children = new();
        }

        private static readonly Lazy<Dictionary<Type, Node>> Graph = new(BuildGraph);

        private static bool IsComponent(Type t)
            => !t.IsAbstract && typeof(IComponent).IsAssignableFrom(t) && t.DeclaringType == null
               && !t.Name.StartsWith("<", StringComparison.Ordinal);

        private static Type Canonical(Type t) => t.IsGenericType && !t.IsGenericTypeDefinition ? t.GetGenericTypeDefinition() : t;

        private static Dictionary<Type, Node> BuildGraph()
        {
            var types = SessionSafetyAnalyzer.TypesOf(App);
            var graph = types.Where(IsComponent).ToDictionary(t => t, _ => new Node());

            foreach (var type in types)
            {
                var root = SessionSafetyAnalyzer.Root(type);
                if (!graph.TryGetValue(root, out var node)) continue;

                foreach (var method in LoopbackTrustIl.Methods(type))
                {
                    byte[]? bytes;
                    try { bytes = method.GetMethodBody()?.GetILAsByteArray(); } catch { bytes = null; }
                    if (bytes == null) continue;

                    bool passwordLiteral = false, markupPassword = false, addAttribute = false, addMarkup = false;
                    foreach (var ins in SessionSafetyAnalyzer.Decode(bytes))
                    {
                        if (ins.Op == OpCodes.Ldstr)
                        {
                            string literal;
                            try { literal = method.Module.ResolveString(ins.Token); } catch { continue; }
                            if (string.Equals(literal, "password", StringComparison.Ordinal)) passwordLiteral = true;
                            if (literal.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)
                                || literal.Contains("type='password'", StringComparison.OrdinalIgnoreCase))
                                markupPassword = true;
                            continue;
                        }

                        if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt) continue;
                        var callee = SessionSafetyAnalyzer.Resolve(method.Module, ins.Token, method);
                        if (callee?.DeclaringType != typeof(RenderTreeBuilder)) continue;

                        if (callee.Name == nameof(RenderTreeBuilder.AddAttribute)) addAttribute = true;
                        else if (callee.Name == nameof(RenderTreeBuilder.AddMarkupContent)) addMarkup = true;
                        else if (callee.Name == nameof(RenderTreeBuilder.OpenComponent) && callee.IsGenericMethod)
                        {
                            var child = Canonical(callee.GetGenericArguments()[0]);
                            if (child.Assembly == App) node.Children.Add(child);
                        }
                    }

                    if ((passwordLiteral && addAttribute) || (markupPassword && addMarkup))
                    {
                        node.Direct = true;
                        node.Evidence.Add(type.Name + "::" + method.Name);
                    }
                }
            }

            return graph;
        }

        /// <summary>The components reached from <paramref name="start"/> (itself included) and, for each that
        /// renders a password input directly, the path that reached it.</summary>
        private static (HashSet<Type> Closure, List<string> PasswordPaths) Walk(Type start)
        {
            var graph = Graph.Value;
            var seen = new HashSet<Type>();
            var paths = new List<string>();
            var stack = new Stack<(Type T, string Path)>();
            stack.Push((start, start.Name));
            while (stack.Count > 0)
            {
                var (t, path) = stack.Pop();
                if (!seen.Add(t)) continue;
                if (!graph.TryGetValue(t, out var node)) continue;
                if (node.Direct) paths.Add(path + " [" + string.Join(", ", node.Evidence.Distinct()) + "]");
                foreach (var child in node.Children) stack.Push((child, path + " -> " + child.Name));
            }
            return (seen, paths);
        }

        [Fact]
        public void Every_page_that_renders_a_password_input_is_marked()
        {
            var graph = Graph.Value;

            // Non-vacuity: the literal rule must be alive. AdminGuard's recovery form is a password input in every
            // profile; if this fails, the detector (not the pages) changed.
            var adminGuard = graph.Keys.FirstOrDefault(t => t.Name == "AdminGuard");
            Assert.True(adminGuard != null && graph[adminGuard].Direct,
                "specimen control: AdminGuard must be found rendering a password input. WHAT TO CHECK: how Razor "
                + "compiles <input type=\"password\"> in this SDK (the AddAttribute/AddMarkupContent rules above).");

            var routable = graph.Keys.Where(t => t.IsDefined(typeof(Microsoft.AspNetCore.Components.RouteAttribute), false)).ToList();
            var rendering = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var page in routable)
            {
                var (_, paths) = Walk(page);
                if (paths.Count > 0) rendering[page.FullName!] = paths;
            }

            var marked = new SortedSet<string>(
                SessionSafetyAnalyzer.TypesOf(App).Where(SecretEntryPolicy.IsMarked).Select(t => t.FullName!), StringComparer.Ordinal);

            _out.WriteLine($"PROFILE ASSEMBLY: {App.Location}");
            _out.WriteLine($"ROUTABLE PAGES: {routable.Count}; RENDER A PASSWORD INPUT: {rendering.Count}; MARKED: {marked.Count}");
            foreach (var (page, paths) in rendering)
                foreach (var p in paths) _out.WriteLine($"  {page}: {p}");
            foreach (var m in marked) _out.WriteLine($"  marked: {m}");

            var unmarked = rendering.Keys.Where(k => !marked.Contains(k)).ToList();
            var stale = marked.Where(m => !rendering.ContainsKey(m)).ToList();

            Assert.True(unmarked.Count == 0,
                "Routable page(s) that render a password input but are NOT marked [CarriesSecretInput]: "
                + string.Join(", ", unmarked) + ". Add `@attribute [CarriesSecretInput]` to each (INV-8f: a password "
                + "travels only over HTTPS or loopback, and SecretEntryGate refuses only MARKED pages).");
            Assert.True(stale.Count == 0,
                "Type(s) marked [CarriesSecretInput] that are not a routable page rendering a password input: "
                + string.Join(", ", stale) + ". Remove the stale mark, or mark the page that really renders the input.");
            Assert.NotEmpty(rendering);
        }

        [Fact]
        public void The_shell_renders_no_password_input_and_routes_through_the_gate()
        {
            var graph = Graph.Value;
            var mainLayout = graph.Keys.Single(t => t.FullName == "SQLTriage.Components.Layout.MainLayout");
            var (closure, paths) = Walk(mainLayout);

            _out.WriteLine($"SHELL CLOSURE: {closure.Count} component(s): " + string.Join(", ", closure.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal)));

            Assert.True(paths.Count == 0,
                "MainLayout renders a password input OUTSIDE the routed page, where SecretEntryGate cannot refuse it: "
                + string.Join("; ", paths));

            // The one refusal place is wired: MainLayout opens SecretEntryGate, and never RouteView itself.
            Assert.Contains(typeof(SQLTriage.Components.Shared.SecretEntryGate), graph[mainLayout].Children);
            Assert.False(OpensRouteView(mainLayout),
                "MainLayout opens RouteView directly; the routed page must go through SecretEntryGate (INV-8f widened).");
            Assert.True(OpensRouteView(typeof(SQLTriage.Components.Shared.SecretEntryGate)),
                "control: SecretEntryGate must open RouteView, or the detector above proves nothing.");
        }

        private static bool OpensRouteView(Type component)
        {
            foreach (var type in SessionSafetyAnalyzer.TypesOf(App).Where(t => SessionSafetyAnalyzer.Root(t) == component))
            foreach (var method in LoopbackTrustIl.Methods(type))
            {
                byte[]? bytes;
                try { bytes = method.GetMethodBody()?.GetILAsByteArray(); } catch { bytes = null; }
                if (bytes == null) continue;
                foreach (var ins in SessionSafetyAnalyzer.Decode(bytes))
                {
                    if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt) continue;
                    var callee = SessionSafetyAnalyzer.Resolve(method.Module, ins.Token, method);
                    if (callee?.DeclaringType == typeof(RenderTreeBuilder) && callee.Name == nameof(RenderTreeBuilder.OpenComponent)
                        && callee.IsGenericMethod && callee.GetGenericArguments()[0] == typeof(Microsoft.AspNetCore.Components.RouteView))
                        return true;
                }
            }
            return false;
        }
    }
}
