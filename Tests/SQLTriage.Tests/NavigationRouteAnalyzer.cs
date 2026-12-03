/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;

namespace SQLTriage.Tests;

/// <summary>
/// Reads the navigation targets a set of compiled types can reach, from their IL, and matches them
/// against route templates. <c>NavigationRouteCensusTests</c> is the census that runs this over the
/// product's Razor components and pins ZERO undeclared targets plus a keyed register.
///
/// <para><b>HOW IT READS.</b> On <see cref="SessionSafetyAnalyzer"/>'s decoder
/// (<see cref="SessionSafetyAnalyzer.Decode"/>, <see cref="SessionSafetyAnalyzer.Resolve"/>), never a
/// third one. Every <c>ldstr</c> in every method of the given types (nested compiler-generated types
/// included when the caller passes them) is resolved through <see cref="Module.ResolveString"/> and
/// read four ways: (1) a string shaped like an app path (<c>/something</c>); a C# <c>const</c>, a
/// <c>RouteConstants</c> field included, compiles to exactly this, so a dead constant and a dead
/// literal look the same here; (2) every <c>href</c> value inside a markup string, because static
/// <c>&lt;a href&gt;</c> markup compiles into one HTML string passed to <c>AddMarkupContent</c>;
/// (3) the string pushed straight after an <c>ldstr "href"</c>, which is how a Razor attribute or a
/// <c>NavLink</c> parameter is emitted, so a relative value such as <c>href="audit"</c> is seen too;
/// (4) a relative string handed to <c>NavigationManager.NavigateTo</c> within three instructions.
/// A path ending in <c>/</c> is an interpolation PREFIX (<c>$"/dashboard/{id}"</c> compiles to the
/// literal <c>/dashboard/</c>) and is declared when a template continues it with a parameter.</para>
///
/// <para><b>EXCLUSIONS, each a named rule with a specimen in the census:</b> a path whose last segment
/// has a file extension (a static asset, served before the router); a path under
/// <see cref="ServedOutsideTheRouter"/> (the minimal API and the framework's own endpoints); and the
/// exact strings in <see cref="NotNavigation"/> (rate units and similar, never a link).</para>
///
/// <para><b>WHAT IT CANNOT SEE</b>, stated so a green run is not read as more than it is:
/// (1) a route built at run time from pieces none of which is a route, such as
/// <c>string.Join("/", ...)</c> or <c>"/" + name</c> (the literal <c>/</c> is the root, which is
/// declared); (2) a route read from DATA: <c>Config/dashboard-config.json</c>'s <c>route</c> values,
/// the NavMenu loops that render them, and anything a user or a file supplies; (3) navigation in
/// JavaScript (<c>wwwroot</c>), which is not IL; (4) a route in a type the caller did not pass: the
/// census walks components, <c>MarqueeRoutes</c> and <c>RouteConstants</c>, not services, and names
/// every <c>NavigateTo</c> caller outside that set; (5) a query string's VALUE is not
/// checked, only the path before <c>?</c>; (6) route constraints: a template carrying one is refused by
/// the census rather than matched loosely. A hit is a string in compiled code; a miss is a statement
/// about the shapes above only.</para>
/// </summary>
internal static class NavigationRouteAnalyzer
{
    /// <summary>Path prefixes answered by something other than the Blazor router: the minimal API
    /// (<c>Data/Services/ApiEndpoints.cs</c>), the server-mode host's own endpoints
    /// (<c>ServerModeService</c> maps <c>/_server/health</c> and <c>/_server/diag</c>), the sign-in
    /// endpoints (<c>SqlTriageAuth</c> maps <c>/auth/login</c>), and the framework's static content.</summary>
    internal static readonly string[] ServedOutsideTheRouter = { "/api/", "/_server/", "/auth/", "/_content/", "/_framework/", "/_blazor" };

    /// <summary>Exact strings shaped like a path that are never a link, each with its reason. Each was
    /// found by this census's own walk (2026-09-22) and read at its site before it was listed.</summary>
    internal static readonly Dictionary<string, string> NotNavigation = new(StringComparer.Ordinal)
    {
        ["/s"] = "a rate unit appended to a number (MB/s)",
        ["/sec"] = "a rate unit appended to a number (batches/sec)",
        ["/min"] = "a rate unit appended to a number (per minute)",
        ["/m"] = "a rate unit in the alert editor's unit label (per minute)",
        ["/hr"] = "a rate unit after a currency amount (dollars per hour)",
        ["/exec"] = "a per-execution unit in a tooltip (ms/exec)",
    };

    /// <summary>One navigation target found in compiled code.</summary>
    internal sealed record Reference(string Type, string Method, string Via, string Raw, string Path, bool IsPrefix)
    {
        /// <summary>The register's key for this target: the path, with a trailing / when it is a prefix.</summary>
        public string Target => IsPrefix ? Path.TrimEnd('/') + "/" : Path;

        public override string ToString() =>
            $"{Type} {Method} [{Via}] \"{Raw}\" -> {Target}" + (IsPrefix ? " (prefix)" : "");
    }

    /// <summary>A path-shaped string an exclusion rule set aside, with the rule's name.</summary>
    internal sealed record SetAside(string Type, string Method, string Raw, string Rule)
    {
        public override string ToString() => $"{Type} {Method} \"{Raw}\" set aside by {Rule}";
    }

    internal sealed class Report
    {
        public List<Reference> References { get; } = new();
        public List<SetAside> SetAsides { get; } = new();
        public List<string> Unreadable { get; } = new();
        public int TypesWalked { get; set; }
        public int MethodsWithIl { get; set; }
        public int StringsRead { get; set; }
    }

    private static readonly Regex PathShape = new(@"^/(?!/)[A-Za-z0-9_\-./?=&%{}:~+]*$", RegexOptions.CultureInvariant);
    private static readonly Regex MarkupHref = new(@"\bhref\s*=\s*([""'])(.*?)\1", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>Every type in <paramref name="asm"/> that implements <see cref="IComponent"/>, plus every type
    /// nested in one (lambda closures, async state machines, the render-tree lambdas).</summary>
    internal static IReadOnlyList<Type> ComponentTypes(Assembly asm)
    {
        var all = SessionSafetyAnalyzer.TypesOf(asm);
        bool IsComponent(Type t)
        {
            try { return typeof(IComponent).IsAssignableFrom(t); } catch { return false; }
        }
        return all.Where(t => IsComponent(Root(t))).ToList();
    }

    /// <summary>Walks every method declared on <paramref name="types"/> (no nested expansion here: pass them).</summary>
    internal static Report Walk(IEnumerable<Type> types)
    {
        var report = new Report();
        foreach (var t in types.Distinct())
        {
            report.TypesWalked++;
            foreach (var m in DeclaredMethods(t))
            {
                byte[]? il;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); }
                catch (Exception ex) { report.Unreadable.Add($"{t.FullName}.{m.Name}: {ex.GetType().Name}"); continue; }
                if (il == null || il.Length == 0) continue;
                report.MethodsWithIl++;
                WalkMethod(m, SessionSafetyAnalyzer.Decode(il), report);
            }
        }
        return report;
    }

    /// <summary>Methods on <paramref name="types"/> that call <c>NavigationManager.NavigateTo</c>. Printed by
    /// the census for the types it does NOT walk, so the boundary of its haystack is on the record.</summary>
    internal static List<string> NavigateToCallers(IEnumerable<Type> types)
    {
        var found = new List<string>();
        foreach (var t in types.Distinct())
            foreach (var m in DeclaredMethods(t))
            {
                byte[]? il;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { continue; }
                if (il == null || il.Length == 0) continue;
                foreach (var x in SessionSafetyAnalyzer.Decode(il))
                {
                    if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) continue;
                    var called = SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m);
                    if (called != null && called.Name == nameof(NavigationManager.NavigateTo) && called.DeclaringType != null
                        && typeof(NavigationManager).IsAssignableFrom(called.DeclaringType))
                    { found.Add((Root(t).FullName ?? t.Name) + "." + OriginName(m)); break; }
                }
            }
        return found.Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    private static void WalkMethod(MethodBase m, List<SessionSafetyAnalyzer.Instr> ins, Report report)
    {
        var type = Owner(m.DeclaringType!).FullName ?? m.DeclaringType!.Name;
        var method = OriginName(m);
        var strings = new string?[ins.Count];
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].Op != OpCodes.Ldstr) continue;
            try { strings[i] = m.Module.ResolveString(ins[i].Token); report.StringsRead++; }
            catch (Exception ex) { report.Unreadable.Add($"{type}.{method} IL_{ins[i].Offset:X4} ldstr: {ex.GetType().Name}"); }
        }

        // One entry per distinct candidate per method: the first way it was read wins, so a NavLink
        // value is reported once as href-attribute rather than again as a bare ldstr.
        var seenHere = new HashSet<string>(StringComparer.Ordinal);
        void Add(string via, string raw, string candidate)
        {
            if (!seenHere.Add(candidate)) return;
            if (!Classify(candidate, out var path, out var prefix, out var rule))
            {
                if (rule != null) report.SetAsides.Add(new SetAside(type, method, raw, rule));
                return;
            }
            report.References.Add(new Reference(type, method, via, raw, path!, prefix));
        }

        for (int i = 0; i < ins.Count; i++)
        {
            var s = strings[i];
            if (s == null) continue;

            // (2) every href inside a markup string.
            if (s.IndexOf("href", StringComparison.OrdinalIgnoreCase) >= 0 && s.IndexOf('<') >= 0)
                foreach (Match mh in MarkupHref.Matches(s))
                    if (Relative(mh.Groups[2].Value) is { } rel) Add("markup-href", mh.Groups[2].Value, rel);

            // (3) the value pushed straight after the attribute name "href".
            if (s == "href" && i + 1 < ins.Count && strings[i + 1] is { } value && Relative(value) is { } hv)
                Add("href-attribute", value, hv);

            // (1) a path-shaped string.
            if (PathShape.IsMatch(s)) Add("ldstr", s, s);

            // (4) a relative string handed to NavigateTo.
            if (s.Length > 0 && s[0] != '/' && IsNavigateToArgument(m, ins, i) && Relative(s) is { } nv)
                Add("navigate-argument", s, nv);
        }
    }

    /// <summary>
    /// The shape rules. True = a navigation target, with its path (query and fragment removed) and
    /// whether it is a prefix. False with a rule = set aside by that named rule; false with no rule =
    /// not path-shaped at all.
    /// </summary>
    internal static bool Classify(string candidate, out string? path, out bool prefix, out string? rule)
    {
        path = null; prefix = false; rule = null;
        if (!PathShape.IsMatch(candidate)) return false;

        var p = candidate;
        int cut = p.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) p = p.Substring(0, cut);
        if (p.Length == 0) return false;

        if (NotNavigation.TryGetValue(p, out var why)) { rule = "NotNavigation(" + p + "): " + why; return false; }
        foreach (var outside in ServedOutsideTheRouter)
            if (p.StartsWith(outside, StringComparison.OrdinalIgnoreCase) || p.Equals(outside.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            { rule = "ServedOutsideTheRouter(" + outside + ")"; return false; }
        var last = p.TrimEnd('/');
        last = last.Substring(last.LastIndexOf('/') + 1);
        if (last.Contains('.') && !last.StartsWith("{", StringComparison.Ordinal)) { rule = "FileExtension(" + last + ")"; return false; }

        prefix = p.Length > 1 && p.EndsWith("/", StringComparison.Ordinal);
        path = p;
        return true;
    }

    /// <summary>
    /// A link value as an app path, or null when it is not one: absolute URLs, fragments, schemes,
    /// a bare query, parent-relative paths and the empty string. A relative value resolves against
    /// the app's base href, which is <c>/</c>.
    /// </summary>
    internal static string? Relative(string v)
    {
        v = v.Trim();
        if (v.Length == 0 || v[0] == '#' || v[0] == '?' || v.StartsWith("//", StringComparison.Ordinal)
            || v.StartsWith("../", StringComparison.Ordinal) || v.Contains(':') || v.Contains(' '))
            return null;
        if (v[0] == '/') return v;
        if (v.StartsWith("./", StringComparison.Ordinal)) v = v.Substring(2);
        return PathShape.IsMatch("/" + v) ? "/" + v : null;
    }

    private static bool IsNavigateToArgument(MethodBase ctx, List<SessionSafetyAnalyzer.Instr> ins, int ldstrIndex)
    {
        for (int k = ldstrIndex + 1; k < ins.Count && k <= ldstrIndex + 3; k++)
        {
            var op = ins[k].Op;
            if (op == OpCodes.Call || op == OpCodes.Callvirt)
            {
                var called = SessionSafetyAnalyzer.Resolve(ctx.Module, ins[k].Token, ctx);
                return called != null && called.Name == nameof(NavigationManager.NavigateTo)
                       && called.DeclaringType != null && typeof(NavigationManager).IsAssignableFrom(called.DeclaringType);
            }
            if (!(op == OpCodes.Ldnull || op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1 || op == OpCodes.Ldc_I4
                  || op == OpCodes.Ldc_I4_S)) return false;
        }
        return false;
    }

    // ── Template matching ─────────────────────────────────────────────────────────────────────────

    /// <summary>True when <paramref name="template"/> serves <paramref name="path"/> (or, for a prefix,
    /// continues it with a parameter). Matching is case-insensitive, as the Blazor router's is.</summary>
    internal static bool Serves(string template, string path, bool prefix)
    {
        var t = Segments(template);
        var p = Segments(path);
        if (prefix)
        {
            if (p.Length >= t.Length) return false;
            for (int i = 0; i < p.Length; i++) if (!SegmentMatches(t[i], p[i])) return false;
            return IsParameter(t[p.Length]);
        }
        if (t.Length > 0 && t[^1].StartsWith("{*", StringComparison.Ordinal))
        {
            if (p.Length < t.Length - 1) return false;
            for (int i = 0; i < t.Length - 1; i++) if (!SegmentMatches(t[i], p[i])) return false;
            return true;
        }
        if (t.Length != p.Length) return false;
        for (int i = 0; i < t.Length; i++) if (!SegmentMatches(t[i], p[i])) return false;
        return true;
    }

    /// <summary>A template segment the matcher above does not model (a constraint or an optional
    /// parameter). The census refuses to run over one rather than match it loosely.</summary>
    internal static bool HasUnmodelledSegment(string template) =>
        Segments(template).Any(s => IsParameter(s) && (s.Contains(':') || s.EndsWith("?}", StringComparison.Ordinal)));

    private static string[] Segments(string s) => s.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    private static bool IsParameter(string seg) => seg.StartsWith("{", StringComparison.Ordinal) && seg.EndsWith("}", StringComparison.Ordinal);
    private static bool SegmentMatches(string t, string p) => IsParameter(t) || string.Equals(t, p, StringComparison.OrdinalIgnoreCase);

    // ── Reflection plumbing ───────────────────────────────────────────────────────────────────────

    private static IEnumerable<MethodBase> DeclaredMethods(Type t)
    {
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                             | BindingFlags.Static | BindingFlags.DeclaredOnly;
        MethodBase[] ms, cs;
        try { ms = t.GetMethods(F); } catch { ms = Array.Empty<MethodBase>(); }
        try { cs = t.GetConstructors(F); } catch { cs = Array.Empty<MethodBase>(); }
        return ms.Concat(cs);
    }

    internal static Type Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    /// <summary>The outermost enclosing type that is a component (a product page, or a hand-written
    /// specimen nested in a test class); the outermost type when none is.</summary>
    internal static Type Owner(Type t)
    {
        Type? owner = null;
        for (var cur = t; cur != null; cur = cur.DeclaringType)
        {
            bool component;
            try { component = typeof(IComponent).IsAssignableFrom(cur); } catch { component = false; }
            if (component) owner = cur;
        }
        return owner ?? Root(t);
    }

    // The authored method name behind an async state machine or a lambda; same rule as
    // SessionSafetyAnalyzer.OriginName, so a finding names a method a developer can search for.
    private static string OriginName(MethodBase m)
    {
        var found = Unmangle(m.Name);
        if (found != null) return found;
        for (var t = m.DeclaringType; t != null; t = t.DeclaringType)
        {
            found = Unmangle(t.Name);
            if (found != null) return found;
        }
        return m.Name;
    }

    private static string? Unmangle(string name)
    {
        int i = 0;
        while (i < name.Length && name[i] == '<') i++;
        if (i == 0) return null;
        int end = name.IndexOf('>', i);
        if (end <= i) return null;
        return name.Substring(i, end - i);
    }
}
