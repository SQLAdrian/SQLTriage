/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using SQLTriage.Data.Services;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-B1 (lane desktop-borrows-service-licence-tier): the borrowed licence state reaches DISPLAY ONLY. Enumerated FROM THE
/// IL of the product assembly (<see cref="U3IlGraph"/>: decoded call instructions, callers folded to the method a person
/// wrote, so a markup lambda counts as BuildRenderTree and a state machine as its method), never from a hand list:
/// <list type="number">
/// <item>(a) every product method that calls <see cref="HostRole.DecideBorrow"/>, <see cref="HostRole.BorrowedServiceTier"/>
///   or <see cref="HostRole.ServiceTierOf"/>, or calls the getter of <see cref="HostEngineLease.LicenceState"/> or
///   <see cref="HostEngineLease.LicenceTier"/>, is on the allow-list below (HostRole's own core, and the named display
///   members). A new reader anywhere, a gate, an entitlement, a seat filter, an export or BuildRenderTree itself, is red.</item>
/// <item>(b) every allowed DISPLAY member returns a string: it hands a sentence to markup, never a tier.</item>
/// <item>(c) no product method outside the allow-list (and <see cref="ServiceTierCopy"/>) names the <see cref="ServiceTier"/>
///   type in its signature, its locals or a callee's signature, and no product field holds one: the label type cannot
///   travel to anything that decides.</item>
/// <item>(d) HARNESS CONTROL: NavMenu.BorrowedBadgeText is seen as a caller on EVERY profile (NavMenu is in every build),
///   and the type scan of (c) sees HostRole.DecideBorrow and NavMenu.BorrowedBadgeText, so an instrument that went blind
///   (a renamed member, a folding change) fails here rather than passing vacuously.</item>
/// <item>(e) every product caller of an allowed DISPLAY member is declared in that member's OWN component (its markup or its own
///   getters): a sentence that another type reads and branches on would carry the borrow into a decision while naming no
///   reader of (a) and no ServiceTier of (c). Harness: NavMenu.BorrowedBadgeText has at least one caller. (Added in the lane
///   after its verifier's F2.)</item>
/// </list>
/// <para><b>Its limit, stated:</b> IL sees direct calls and declared types. It does not see data flow: a value copied into
/// a field of another type, or a page that reads <c>host-engine-lease.json</c> as raw JSON, passes (a). The real guard is
/// the type seam (H1): the borrow is a <see cref="ServiceTier"/>, which no gate, listing or cap accepts, and (c) holds that
/// type inside the allow-list. ActivateFullAuditCard and FullAuditUpsellPill are absent from the community compile, so
/// the allow-list is a SUPERSET of what one profile can show; (b) skips a member its profile does not compile.</para>
/// </summary>
[PinsNoProductNumber("pins no number: asserts that the IL readers of the borrowed host licence form a SUBSET of a named allow-list, "
    + "that each allowed display member returns string, that the ServiceTier type is named only inside the allow-list (a set and "
    + "an emptiness), and two presences as harness controls.")]
public sealed class BorrowedLicenceReaderCensusTests
{
    private readonly ITestOutputHelper _out;
    public BorrowedLicenceReaderCensusTests(ITestOutputHelper output) => _out = output;

    private static U3IlGraph G => U3IlGraph.Product();

    /// <summary>HostRole's own core: the parser, the pure decision, the every-call read, and the page signature (H2).</summary>
    private static readonly HashSet<string> Core = new(StringComparer.Ordinal)
    {
        "SQLTriage.Data.Services.HostRole.ServiceTierOf",
        "SQLTriage.Data.Services.HostRole.DecideBorrow",
        "SQLTriage.Data.Services.HostRole.BorrowedServiceTier",
        "SQLTriage.Data.Services.HostRole.Signature",
    };

    /// <summary>The display members (brief C4/H1): each returns the sentence its markup shows.</summary>
    private static readonly HashSet<string> Display = new(StringComparer.Ordinal)
    {
        "SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText",
        "SQLTriage.Components.Layout.NavMenu.BorrowedBadgeTitle",
        "SQLTriage.Components.Shared.FreeStateBanner.BorrowedPillText",
        "SQLTriage.Components.Shared.ActivateFullAuditCard.BorrowedCardText",
        "SQLTriage.Components.Shared.LiveDataOffNotice.DeferredLine",
    };

    private const string Control = "SQLTriage.Components.Layout.NavMenu.BorrowedBadgeText";

    private static bool IsReader(MethodBase m)
        => (m.DeclaringType == typeof(HostRole) && m.Name is nameof(HostRole.DecideBorrow) or nameof(HostRole.BorrowedServiceTier)
                                                            or nameof(HostRole.ServiceTierOf))
           || (m.DeclaringType == typeof(HostEngineLease) && m.Name is "get_LicenceState" or "get_LicenceTier");   // the two property getters, by IL name

    private static SortedSet<string> Readers()
        => new(G.CallersOf(IsReader).Select(x => U3IlGraph.Name(x.Owner)), StringComparer.Ordinal);

    [Fact]
    public void A_EveryReaderOfTheBorrow_isAnAllowedMember()
    {
        var readers = Readers();
        foreach (var r in readers) _out.WriteLine("reader: " + r);
        Assert.Contains(Control, readers);   // (d) HARNESS: the IL graph sees a component member on this profile
        var outside = readers.Where(r => !Core.Contains(r) && !Display.Contains(r)).ToList();
        Assert.True(outside.Count == 0,
            "INV-B1: these product members read the borrowed host licence and are not display members on the allow-list: "
            + string.Join(", ", outside) + ". The borrow labels; it never decides. Read your OWN bundle instead.");
    }

    [Fact]
    public void B_EveryAllowedDisplayMember_returnsAString()
    {
        var seen = new List<string>();
        foreach (var name in Display)
        {
            var dot = name.LastIndexOf('.');
            var type = G.Asm.GetType(name[..dot]);
            if (type == null) continue;   // not compiled in this profile (ActivateFullAuditCard in community)
            var members = I1ConfigStoreAnalyzer.DeclaredMethods(type).OfType<MethodInfo>().Where(m => m.Name == name[(dot + 1)..]).ToList();
            Assert.True(members.Count > 0, name + " is on the allow-list but its type declares no such member: update the list.");
            foreach (var m in members)
                Assert.True(m.ReturnType == typeof(string), name + " returns " + m.ReturnType + ": a display member hands markup a string, never a tier.");
            seen.Add(name);
        }
        Assert.Contains(Control, seen);   // (d) HARNESS
    }

    private static bool Mentions(Type? t)
    {
        if (t == null) return false;
        if (t == typeof(ServiceTier)) return true;
        if (t.HasElementType && Mentions(t.GetElementType())) return true;
        return t.IsGenericType && t.GetGenericArguments().Any(Mentions);
    }

    private static bool SignatureMentions(MethodBase m)
    {
        try
        {
            if (Mentions(m.DeclaringType)) return true;
            if (m is MethodInfo mi && (Mentions(mi.ReturnType) || (mi.IsGenericMethod && mi.GetGenericArguments().Any(Mentions)))) return true;
            return m.GetParameters().Any(p => Mentions(p.ParameterType));
        }
        catch (Exception) { return false; }
    }

    private static bool LocalsMention(MethodBase m)
    {
        try { return m.GetMethodBody()?.LocalVariables.Any(l => Mentions(l.LocalType)) == true; }
        catch (Exception) { return false; }
    }

    [Fact]
    public void C_TheServiceTierType_isNamedOnlyInsideTheAllowList()
    {
        var g = G;
        var named = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in g.Types)
        {
            if (t == typeof(ServiceTier)) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                if (SignatureMentions(m) || LocalsMention(m) || g.CallsOf(m).Any(c => SignatureMentions(c.Callee)))
                    named.Add(U3IlGraph.Name(g.OwnerOf(m)));
            }
        }
        foreach (var n in named) _out.WriteLine("names ServiceTier: " + n);
        Assert.Contains("SQLTriage.Data.Services.HostRole.DecideBorrow", named);   // (d) HARNESS: the scan sees a signature
        Assert.Contains(Control, named);                                            // (d) HARNESS: and a local in a component

        var copy = typeof(ServiceTierCopy).FullName + ".";
        var outside = named.Where(n => !Core.Contains(n) && !Display.Contains(n) && !n.StartsWith(copy, StringComparison.Ordinal)).ToList();
        Assert.True(outside.Count == 0,
            "INV-B1 (H1 type seam): these product members name the ServiceTier label type outside the allow-list: "
            + string.Join(", ", outside) + ". A borrow is a label; pass the sentence, not the tier.");

        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var fields = g.Types.Where(t => t != typeof(ServiceTier))
            .SelectMany(t => { try { return t.GetFields(F).Where(f => Mentions(f.FieldType)).Select(f => U3IlGraph.Root(t).FullName + "." + f.Name); }
                               catch (Exception) { return Enumerable.Empty<string>(); } })
            .ToList();
        Assert.True(fields.Count == 0, "INV-B1: a product field holds a ServiceTier (a borrow kept for later): " + string.Join(", ", fields));
    }
    [Fact]
    public void E_EveryCallerOfADisplayMember_isItsOwnComponent()
    {
        // Gate G-3: HostRole.Signature returns a string built from the borrow, so it is watched like a display member: its
        // callers must be HostRole itself (Status).
        bool IsDisplay(MethodBase m) => m.DeclaringType != null && (Display.Contains(U3IlGraph.Root(m.DeclaringType).FullName + "." + m.Name)
                                                                    || (m.DeclaringType == typeof(HostRole) && m.Name == nameof(HostRole.Signature)));
        var calls = G.CallersOf(IsDisplay).ToList();
        foreach (var (owner, call) in calls) _out.WriteLine("display caller: " + U3IlGraph.Name(owner) + " -> " + U3IlGraph.Name(call.Callee));
        Assert.Contains(calls, c => U3IlGraph.Name(c.Call.Callee) == Control);   // (e) HARNESS: the badge text is seen being called
        var foreign = calls.Where(c => c.Owner.DeclaringType == null || c.Call.Callee.DeclaringType == null
                                       || U3IlGraph.Root(c.Owner.DeclaringType) != U3IlGraph.Root(c.Call.Callee.DeclaringType))
                           .Select(c => U3IlGraph.Name(c.Owner) + " -> " + U3IlGraph.Name(c.Call.Callee)).Distinct().ToList();
        Assert.True(foreign.Count == 0,
            "INV-B1: a borrowed-tier sentence is read outside its own component: " + string.Join(", ", foreign)
            + ". Another type that reads the sentence can branch on it; the borrow labels, it never decides.");
    }

}
