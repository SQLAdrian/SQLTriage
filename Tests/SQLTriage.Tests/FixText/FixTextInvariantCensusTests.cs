/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.FixText;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// The structural censuses of lane sqltriage-fix-text-for-named-objects (brief section 0). Every fact is a SET, a
/// PRESENCE or an EMPTINESS read from reflection or the compiled product IL (ProductIl), never a pinned count, so it
/// holds on both profiles and every configuration.
/// <list type="bullet">
/// <item>I-2: <see cref="FixClass"/> anchors the set. Both directions: each value has exactly one <see cref="FixSubject"/>
/// subtype, one composer template and one offender-contract entry, and every subtype, template and contract entry
/// belongs to exactly one value. Each template returns a non-empty statement, summary and cost for its sample.</item>
/// <item>I-2: <see cref="ObjectFix"/> is a sealed class with get-only properties and ONE constructor, and that constructor
/// is called (newobj) only inside <see cref="ObjectFixComposer"/>.</item>
/// <item>I-2: no AlertSubjectCatalogue entry that maps to a fix class carries a constant advice string.</item>
/// <item>I-3: nothing in the FixText namespace references a System.Data or Microsoft.Data.SqlClient type.</item>
/// </list>
/// Limit: the IL walk sees direct references (calls, newobj, field and type tokens, signatures). A data-access type
/// reached only through reflection or <c>dynamic</c> would not show; the namespace holds neither today.
/// </summary>
// Lane sqltriage-fix-text-for-named-objects (2026-10-14, I-2/I-3): reflection and IL reads that assert sets, presences and emptiness only.
[PinsNoProductNumber("pins no number: asserts that each FixClass has exactly one subject type, template and contract entry (a one-to-one "
    + "set mapping, both directions), that ObjectFix is constructed inside the composer (a presence) and nowhere else (an "
    + "emptiness), that no fix-class alert entry carries constant advice (an emptiness) and that the FixText namespace "
    + "references no data-access type (an emptiness); every site and count it prints is information.")]
public sealed class FixTextInvariantCensusTests
{
    private readonly ITestOutputHelper _out;
    public FixTextInvariantCensusTests(ITestOutputHelper output) => _out = output;

    private static IReadOnlyList<Type> SubjectTypes() =>
        ProductIl.Types(ProductIl.Product).Where(t => typeof(FixSubject).IsAssignableFrom(t) && !t.IsAbstract).ToList();

    [Fact]
    public void Every_fix_class_has_one_subject_one_template_one_contract_entry()
    {
        var classes = Enum.GetValues<FixClass>();
        var problems = new List<string>();

        // Subject types <-> the sample table (so a new subtype without a sample is red, and the samples are real types).
        var subjects = SubjectTypes();
        var samples = ObjectFixComposerTests.Samples();
        foreach (var t in subjects.Where(t => !samples.Any(s => s.GetType() == t))) problems.Add($"subject {t.Name} has no sample in ObjectFixComposerTests.Samples");
        foreach (var s in samples.Where(s => !subjects.Contains(s.GetType()))) problems.Add($"sample {s.GetType().Name} is not a product FixSubject type");
        foreach (var t in subjects.Where(t => !t.IsSealed)) problems.Add($"subject {t.Name} is not sealed");

        // Class -> exactly one subject type (by each sample's own Class).
        foreach (var c in classes)
        {
            var n = samples.Count(s => s.Class == c);
            if (n != 1) problems.Add($"{c}: {n} subject types (expected exactly one)");
        }

        // Templates: keyed by exactly the subject types; each template's class is its subject's class; one per class.
        var templates = ObjectFixComposer.Templates;
        foreach (var t in subjects.Where(t => !templates.ContainsKey(t))) problems.Add($"subject {t.Name} has no composer template");
        foreach (var k in templates.Keys.Where(k => !subjects.Contains(k))) problems.Add($"template keyed by {k.Name}, not a product subject type");
        foreach (var s in samples)
            if (templates.TryGetValue(s.GetType(), out var tpl) && tpl.Class != s.Class)
                problems.Add($"template for {s.GetType().Name} says {tpl.Class}, the subject says {s.Class}");
        foreach (var c in classes)
        {
            var n = templates.Values.Count(v => v.Class == c);
            if (n != 1) problems.Add($"{c}: {n} composer templates (expected exactly one)");
        }

        // Contract: one wire name and one reader per class, and nothing else.
        foreach (var c in classes)
        {
            var n = OffenderContract.WireNames.Values.Count(v => v == c);
            if (n != 1) problems.Add($"{c}: {n} offender wire names (expected exactly one)");
            if (!OffenderContract.Readers.ContainsKey(c)) problems.Add($"{c}: no offender contract reader");
        }
        foreach (var k in OffenderContract.Readers.Keys.Where(k => !classes.Contains(k))) problems.Add($"contract reader for unknown class {k}");

        // Each template answers its sample with a non-empty statement, summary and cost.
        foreach (var s in samples)
        {
            var o = ObjectFixComposer.Compose(s, ObjectFixComposerTests.Enterprise2022RgOff);
            if (o.Fix is not { } f) { problems.Add($"{s.Class}: the sample gave no fix: {o.Unavailable}"); continue; }
            if (f.Class != s.Class) problems.Add($"{s.Class}: the fix says {f.Class}");
            if (string.IsNullOrWhiteSpace(f.Statement)) problems.Add($"{s.Class}: empty statement");
            if (string.IsNullOrWhiteSpace(f.Summary)) problems.Add($"{s.Class}: empty summary");
            if (string.IsNullOrWhiteSpace(f.Cost)) problems.Add($"{s.Class}: empty cost (I-4)");
            if (string.IsNullOrWhiteSpace(ObjectFixComposer.Summarize(s))) problems.Add($"{s.Class}: Summarize gave nothing");
        }

        // Lane change-plan-1 (R2, F6): the SAME loop, widened over every composer BRANCH. FixClass is enumerated from the
        // enum, so a class with no branch fixture is red; each branch must carry every change-plan field, never Unset,
        // and a rollback that names the value the fixture captured (I2), with no <token> and never "captured value".
        var branches = ObjectFixComposerTests.Branches();
        foreach (var c in classes.Where(c => !branches.Any(b => b.Subject.Class == c))) problems.Add($"{c}: no branch fixture in ObjectFixComposerTests.Branches");
        foreach (var b in branches)
        {
            var o = ObjectFixComposer.Compose(b.Subject, b.Traits);
            if (o.Fix is not { } f) { problems.Add($"{b.Name}: the branch gave no fix: {o.Unavailable}"); continue; }
            if (f.Risk == FixRisk.Unset) problems.Add($"{b.Name}: Risk is Unset");
            if (f.Disruption == FixDisruption.Unset) problems.Add($"{b.Name}: Disruption is Unset");
            if (f.RollbackKind == FixRollbackKind.Unset) problems.Add($"{b.Name}: RollbackKind is Unset");
            if (f.Database is null) problems.Add($"{b.Name}: Database is null");
            if (f.Preconditions.Count == 0) problems.Add($"{b.Name}: no precondition");
            foreach (var p in f.Preconditions.Where(p => p.Kind == FixPreconditionKind.Unset)) problems.Add($"{b.Name}: an Unset precondition");
            if (string.IsNullOrWhiteSpace(f.Verify)) problems.Add($"{b.Name}: empty Verify");
            if (string.IsNullOrWhiteSpace(f.Rollback)) { problems.Add($"{b.Name}: empty Rollback"); continue; }
            if (System.Text.RegularExpressions.Regex.IsMatch(f.Rollback, @"<[A-Za-z_]+>")) problems.Add($"{b.Name}: a <token> in the rollback: {f.Rollback}");
            if (f.Rollback.Contains("captured value", StringComparison.OrdinalIgnoreCase)) problems.Add($"{b.Name}: the rollback says \"captured value\" instead of the value: {f.Rollback}");
            if (b.Captured is { } v && !f.Rollback.Contains(v, StringComparison.Ordinal)) problems.Add($"{b.Name}: the rollback does not name the captured value '{v}': {f.Rollback}");
            foreach (var p in f.Preconditions)
                if (System.Text.RegularExpressions.Regex.IsMatch(p.Expected, @"<[A-Za-z_]+>") || string.IsNullOrWhiteSpace(p.Expected))
                    problems.Add($"{b.Name}: precondition {p.Kind} expects '{p.Expected}'");
        }

        foreach (var p in problems) _out.WriteLine(p);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void ObjectFix_is_a_sealed_class_with_get_only_properties_and_one_constructor()
    {
        var t = typeof(ObjectFix);
        Assert.True(t.IsSealed && t.IsClass, "ObjectFix must be a sealed class");
        Assert.True(t.GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is null,
            "ObjectFix must not be a record (a record has `with`, which copies a fix outside the composer)");
        var writable = t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(p => p.SetMethod != null).Select(p => p.Name).ToList();
        Assert.True(writable.Count == 0, "ObjectFix properties with a setter or init: " + string.Join(", ", writable));
        var ctors = t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.True(ctors.Length == 1, $"ObjectFix must have ONE constructor (the census below watches it); it has {ctors.Length}");
    }

    /// <summary>Lane change-plan-1 (F12): the pre-check type has ObjectFix's shape, so a precondition is made only where
    /// the census below allows.</summary>
    [Fact]
    public void FixPrecondition_is_a_sealed_class_with_get_only_properties_and_one_constructor()
    {
        var t = typeof(FixPrecondition);
        Assert.True(t.IsSealed && t.IsClass, "FixPrecondition must be a sealed class");
        Assert.True(t.GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is null, "FixPrecondition must not be a record");
        var writable = t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(p => p.SetMethod != null).Select(p => p.Name).ToList();
        Assert.True(writable.Count == 0, "FixPrecondition properties with a setter or init: " + string.Join(", ", writable));
        var ctors = t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.True(ctors.Length == 1, $"FixPrecondition must have ONE constructor; it has {ctors.Length}");
        Assert.NotNull(ctors[0].GetCustomAttribute<System.Text.Json.Serialization.JsonConstructorAttribute>());
    }

    /// <summary>System.Text.Json binds a constructor parameter to the property of the same name (ignoring case); a
    /// parameter with no such property throws on EVERY run read (brief R2). Both persisted types.</summary>
    [Fact]
    public void Every_constructor_parameter_of_the_persisted_fix_types_names_a_property()
    {
        foreach (var t in new[] { typeof(ObjectFix), typeof(FixPrecondition) })
        {
            var props = t.GetProperties().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var orphans = t.GetConstructors().Single().GetParameters().Where(p => !props.Contains(p.Name!)).Select(p => p.Name).ToList();
            Assert.True(orphans.Count == 0, $"{t.Name} constructor parameters with no property of that name: {string.Join(", ", orphans)}");
        }
    }

    [Fact]
    public void ObjectFix_is_constructed_only_by_the_composer()
    {
        var outside = new List<string>();
        var inside = 0;
        var watched = new[] { typeof(ObjectFix), typeof(FixPrecondition) };
        var seen = new HashSet<Type>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                foreach (var c in ProductIl.Callees(m))
                {
                    if (c is not ConstructorInfo || !watched.Contains(c.DeclaringType)) continue;
                    seen.Add(c.DeclaringType!);
                    var owner = ProductIl.OuterType(m.DeclaringType!);
                    while (owner.DeclaringType is not null) owner = owner.DeclaringType;
                    if (owner == typeof(ObjectFixComposer)) inside++;
                    else outside.Add(ProductIl.OwnerOf(m).Key);
                }
        _out.WriteLine($"composer construction sites: {inside}");
        Assert.True(inside > 0, "liveness: ObjectFixComposer no longer constructs ObjectFix, so the census sees nothing");
        foreach (var w in watched) Assert.True(seen.Contains(w), $"liveness: no construction of {w.Name} was seen, so the census sees nothing for it");
        Assert.True(outside.Count == 0, "ObjectFix or FixPrecondition is constructed outside ObjectFixComposer (I-1: ONE composer): " + string.Join(", ", outside.Distinct()));
    }

    [Fact]
    public void No_alert_entry_that_maps_to_a_fix_class_carries_constant_advice()
    {
        var mapped = AlertSubjectCatalogue.Entries.Where(kv => kv.Value.Fix is not null).ToList();
        foreach (var kv in mapped) _out.WriteLine($"{kv.Key} -> {kv.Value.Fix}");
        Assert.True(AlertSubjectCatalogue.Entries.TryGetValue("vlf_count", out var vlf) && vlf.Fix == FixClass.LogGrowth,
            "vlf_count must map to FixClass.LogGrowth: its advice is the composer's Summary (brief 2.3, F12)");
        var constant = mapped.Where(kv => kv.Value.Advice is not null).Select(kv => kv.Key).ToList();
        Assert.True(constant.Count == 0, "Alerts that map to a fix class but carry a constant advice string (route it through ObjectFixComposer.Summarize): "
            + string.Join(", ", constant));
        var unresolvable = mapped.Where(kv => !AlertSubjectResolver.Implements(kv.Value.Resolver)).Select(kv => kv.Key).ToList();
        Assert.True(unresolvable.Count == 0, "Alerts that map to a fix class with no resolver to name the object: " + string.Join(", ", unresolvable));
    }

    private static bool IsDataAccess(Type? t)
    {
        if (t is null) return false;
        if (t.HasElementType) return IsDataAccess(t.GetElementType());
        var ns = t.Namespace ?? "";
        if (ns == "System.Data" || ns.StartsWith("System.Data.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Data.SqlClient", StringComparison.Ordinal))
            return true;
        return t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsDataAccess);
    }

    private static IEnumerable<Type> TypeTokens(MethodBase m)
    {
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is not { Length: > 0 }) yield break;
        foreach (var ins in SessionSafetyAnalyzer.Decode(il))
        {
            if (ins.Op.OperandType is not (OperandType.InlineType or OperandType.InlineTok)) continue;
            Type? t = null;
            try
            {
                t = m.Module.ResolveType(ins.Token,
                    m.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null,
                    m.IsGenericMethod ? m.GetGenericArguments() : null);
            }
            catch { }
            if (t is not null) yield return t;
        }
    }

    [Fact]
    public void The_fix_text_namespace_references_no_data_access_type()
    {
        var ns = typeof(ObjectFixComposer).Namespace!;
        var types = ProductIl.Types(ProductIl.Product).Where(t =>
        {
            var top = t;
            while (top.DeclaringType is not null) top = top.DeclaringType;
            return top.Namespace == ns;
        }).ToList();
        Assert.Contains(typeof(ObjectFixComposer), types);
        Assert.Contains(typeof(OffenderContract), types);

        var hits = new List<string>();
        foreach (var t in types)
        {
            if (IsDataAccess(t.BaseType)) hits.Add($"{t.FullName} : {t.BaseType}");
            foreach (var f in t.GetFields(ProductIl.All).Where(f => IsDataAccess(f.FieldType))) hits.Add($"{t.FullName}.{f.Name} field {f.FieldType}");
            foreach (var m in ProductIl.Methods(t))
            {
                if (m is MethodInfo mi && IsDataAccess(mi.ReturnType)) hits.Add($"{t.FullName}.{m.Name} returns {mi.ReturnType}");
                foreach (var p in m.GetParameters().Where(p => IsDataAccess(p.ParameterType))) hits.Add($"{t.FullName}.{m.Name}({p.ParameterType})");
                foreach (var c in ProductIl.Callees(m).Where(c => IsDataAccess(c.DeclaringType))) hits.Add($"{t.FullName}.{m.Name} calls {c.DeclaringType}.{c.Name}");
                foreach (var (_, f) in ProductIl.Fields(m).Where(x => IsDataAccess(x.Field.DeclaringType) || IsDataAccess(x.Field.FieldType)))
                    hits.Add($"{t.FullName}.{m.Name} touches {f.DeclaringType}.{f.Name}");
                foreach (var tt in TypeTokens(m).Where(IsDataAccess)) hits.Add($"{t.FullName}.{m.Name} names {tt}");
            }
        }
        _out.WriteLine($"types read in {ns}: {types.Count}");
        Assert.True(hits.Count == 0, "I-3: the fix-text namespace must not reference a data-access type (SQLTriage never runs a composed fix):\n  "
            + string.Join("\n  ", hits.Distinct()));
    }

    [Fact]
    public void The_data_access_detector_sees_a_data_access_type()
    {
        // Control for the census above: its predicate is not vacuous.
        Assert.True(IsDataAccess(typeof(Microsoft.Data.SqlClient.SqlConnection)));
        Assert.True(IsDataAccess(typeof(System.Data.IDataRecord)));
        Assert.True(IsDataAccess(typeof(List<System.Data.IDataRecord>)));
        Assert.False(IsDataAccess(typeof(System.Xml.Linq.XElement)));
    }
}
