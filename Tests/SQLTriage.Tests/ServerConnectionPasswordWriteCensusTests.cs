/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;
using Census = SQLTriage.Tests.CredentialProtectionCallerCensusTests.Census;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane onboarding-stores-plaintext-sql-password): no product code assigns a plain-text password to
/// <see cref="ServerConnection.Password"/> where it can reach a settings store. A NEW secret is written only through
/// <see cref="ServerConnection.SetPassword"/>, which protects it with <see cref="CredentialProtector.Encrypt"/> and throws
/// <see cref="CredentialProtectionException"/> before it assigns. Until this lane the Onboarding page assigned the typed
/// password straight into the record it then added, so the plain text sat in server-connections.json.
///
/// <para><b>How.</b> A structural walk of the PRODUCT assembly's compiled IL, on <see cref="I1ConfigStoreAnalyzer"/>'s
/// decoder through <see cref="CredentialProtectionCallerCensusTests"/>' walk: every <c>call</c> or <c>callvirt</c> whose
/// resolved target is the setter <c>ServerConnection.set_Password</c> (an object initializer's <c>Password = x</c>
/// compiles to the same setter call). A compiler-generated state machine or lambda is folded into the method that declares
/// it. Every writer found must be in <see cref="Register"/> with its kind and reason; a registered writer whose type is
/// compiled but that no longer writes is stale. A <see cref="Kind.Copy"/> writer must also read the getter
/// <c>get_Password</c> somewhere in the same method (a structural presence check, not a data flow).</para>
///
/// <para><b>Blind spots, declared.</b> (1) Reflection, including System.Text.Json deserialization of the stored file,
/// which sets the property through its own emitted accessors and never appears as a call in product IL: that is the
/// LOAD of a value already stored, and the load-time migration then protects any legacy plain text through SetPassword
/// (in memory only: <c>ServerConnectionManager.LoadConnections</c> writes nothing back). (2) Data flow: a Copy writer's
/// getter read is proved present, not proved to be the value it assigns. (3) An expression tree or reflection that names the
/// setter through a member-info token is not seen. A method-group delegate (<c>ldftn</c>/<c>ldvirtftn</c>) IS seen, because
/// <c>Census.CallOps</c> includes both, so it is enumerated as a writer like a call. (4) Code the profile does not compile:
/// a registered entry whose type is absent is printed NOT COMPILED IN THIS PROFILE and not asserted
/// (<c>Pages.EnvironmentView</c> is full-only). (5) The memory-only claim of <see cref="Kind.MemoryOnly"/> is read, not
/// measured: nothing here proves those objects never reach AddConnection or UpdateConnection. (6) Writes of a password on
/// other types (SqlConnectionStringBuilder, the notification channels, AuditCliArgs) are out of this census.</para>
///
/// <para>Pins no number: every assertion is a presence, an emptiness or a boolean, which is why it sits on
/// a <see cref="PinsNoProductNumberAttribute"/> mark for <c>ProductCountGuardCensusTests</c>. Deliberately NOT under Gated\, so it runs in community too.</para>
/// </summary>
// Walks the product IL (on I1ConfigStoreAnalyzer's decoder, lambdas and state machines folded with
// CredentialProtectionCallerCensusTests.Census.OwnerOf) for every direct write of ServerConnection.Password
// and every read of its getter (lane onboarding-stores-plaintext-sql-password). Deliberately NOT under
// Gated\.
[PinsNoProductNumber("pins no number: asserts that the property's accessors resolve, that the walk saw IL, that the writers "
    + "found are non-empty and include the always-compiled ones, that the unregistered, stale and "
    + "copy-without-a-read lists are empty, plus specimen presence and absence checks. Nothing frozen, "
    + "nothing to invalidate.")]
public sealed class ServerConnectionPasswordWriteCensusTests
{
    private readonly ITestOutputHelper _out;
    public ServerConnectionPasswordWriteCensusTests(ITestOutputHelper output) => _out = output;

    internal enum Kind
    {
        /// <summary>Protects the value before it assigns (SetPassword: its clear to null and its protected write).</summary>
        Protector,
        /// <summary>Assigns a value read from another record's <see cref="ServerConnection.Password"/>: already the stored form.</summary>
        Copy,
        /// <summary>Builds an object that lives in memory only and never reaches a save.</summary>
        MemoryOnly,
    }

    internal sealed record Entry(Kind Kind, string Reason);

    /// <summary>
    /// Every product method that writes <see cref="ServerConnection.Password"/> directly, keyed
    /// <c>DeclaringType.FullName.Method</c>. Onboarding is NOT here: since this lane it calls SetPassword, which is
    /// classified in <c>CredentialProtectionCallerCensusTests</c> (Onboarding.BuildFirstConnection, ConfirmAndConnect).
    /// Nor are the load migration, CredentialPorter.Import or the Servers dialog's ApplyDialogPassword: all three go
    /// through SetPassword.
    /// </summary>
    private static readonly Dictionary<string, Entry> Register = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Models.ServerConnection.SetPassword"] = new(Kind.Protector,
            "clears to null on an empty input; otherwise assigns the value CredentialProtector.Encrypt returned, computed "
            + "first, so a refusal assigns nothing"),
        ["SQLTriage.Data.Models.ServerConnection.CloneForEdit"] = new(Kind.Copy,
            "the edit dialog's copy carries this record's own stored (protected) value"),
        ["SQLTriage.Pages.Servers.SaveConnection"] = new(Kind.Copy,
            "the multi-server add copies EditingConnection.Password, which ApplyDialogPassword has already set through "
            + "SetPassword (or kept as the stored value) earlier in the same method"),
        ["SQLTriage.Pages.EnvironmentView.AddDiscoveredToCatalogue"] = new(Kind.Copy,
            "dig-deeper copies the seed record's stored value; the seed is a record read from the connection store"),
        ["SQLTriage.Cli.EphemeralConnectionFactory.Build"] = new(Kind.MemoryOnly,
            "the CLI's --audit connection: plain text in memory only, never passed to AddConnection or UpdateConnection "
            + "(class doc; CliAuditHost). It relies on CredentialProtector.Decrypt accepting an unprefixed value"),
    };

    /// <summary>Writers every profile compiles: the haystack floor.</summary>
    private static readonly string[] AlwaysCompiled =
    {
        "SQLTriage.Data.Models.ServerConnection.SetPassword",
        "SQLTriage.Data.Models.ServerConnection.CloneForEdit",
        "SQLTriage.Pages.Servers.SaveConnection",
    };

    private static MethodBase Setter() =>
        typeof(ServerConnection).GetProperty(nameof(ServerConnection.Password))?.SetMethod!;

    private static MethodBase Getter() =>
        typeof(ServerConnection).GetProperty(nameof(ServerConnection.Password))?.GetMethod!;

    private static readonly Func<string, CredentialProtectionCallerCensusTests.Entry?> NoPassThrough = _ => null;

    // ── 1. THE census ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_writer_of_the_stored_password_is_registered_with_its_kind()
    {
        var product = typeof(ServerConnection).Assembly;
        var setter = Setter();
        var getter = Getter();
        (setter != null && getter != null).Should().BeTrue("the census seed is ServerConnection.Password's setter and the "
            + "copy check reads its getter. WHAT TO CHECK: whether the property was renamed or lost an accessor.");

        var types = I1ConfigStoreAnalyzer.TypesOf(product);
        var writes = Census.Walk(types, new[] { setter! }, NoPassThrough, null);
        var reads = Census.Walk(types, new[] { getter! }, NoPassThrough, null);

        _out.WriteLine($"PRODUCT: {product.Location}");
        _out.WriteLine($"WALK: methods with IL seen={writes.MethodsSeen}");
        foreach (var s in writes.Sites.OrderBy(s => s.Owner, StringComparer.Ordinal).ThenBy(s => s.Offset))
            _out.WriteLine($"WRITER {s} [{(Register.TryGetValue(s.Owner, out var e) ? e.Kind.ToString() : "UNREGISTERED")}]");
        var absent = Census.NotCompiled(Register.Keys, name => product.GetType(name));
        foreach (var k in absent) _out.WriteLine("NOT COMPILED IN THIS PROFILE: " + k);

        writes.MethodsSeen.Should().BeTrue("the walk must have read product IL before an empty result means anything.");
        writes.Sites.Should().NotBeEmpty("SetPassword writes the setter, so an empty result means the walk is blind. "
            + "WHAT TO CHECK: the decoder, the token resolution and the seed.");
        foreach (var known in AlwaysCompiled)
            writes.Sites.Any(s => s.Owner == known).Should().BeTrue($"{known} is compiled in every profile and writes "
                + "ServerConnection.Password; not finding it means the walk cannot see a writer it must see. WHAT TO CHECK: "
                + "whether the write moved (it is then listed as UNREGISTERED above) or the folding broke.");

        var unregistered = writes.Sites.Where(s => !Register.ContainsKey(s.Owner)).Select(s => s.ToString()).ToList();
        unregistered.Should().BeEmpty(
            "these product methods assign ServerConnection.Password directly and nobody has classified them: "
            + string.Join(" | ", unregistered) + ". Since lane onboarding-stores-plaintext-sql-password a NEW secret is "
            + "written only through ServerConnection.SetPassword, which protects it first; a direct assignment of a typed "
            + "password puts plain text into server-connections.json. WHAT TO CHECK, for each: call SetPassword instead. "
            + "Register it here only if it copies another record's stored Password (Copy) or builds an object that never "
            + "reaches a save (MemoryOnly), with the reason you verified.");

        var stale = Census.Vanished(Register.Keys, writes.Sites, name => product.GetType(name));
        stale.Should().BeEmpty(
            "these registered writers exist in this build and no longer write ServerConnection.Password: "
            + string.Join(" | ", stale) + ". WHAT TO CHECK: whether the write moved to another method (it is then listed as "
            + "UNREGISTERED) or was removed, and then remove or move the entry.");

        var readers = new HashSet<string>(reads.Sites.Select(s => s.Owner), StringComparer.Ordinal);
        var copiesWithoutRead = writes.Sites
            .Where(s => Register.TryGetValue(s.Owner, out var e) && e.Kind == Kind.Copy && !readers.Contains(s.Owner))
            .Select(s => s.ToString()).Distinct().ToList();
        copiesWithoutRead.Should().BeEmpty(
            "these writers are registered as a Copy of another record's stored Password but never read "
            + "ServerConnection.Password: " + string.Join(" | ", copiesWithoutRead) + ". WHAT TO CHECK: what they assign "
            + "now. A typed or generated value must go through SetPassword.");
    }

    // ── 2. The instrument's own controls ─────────────────────────────────────────────────────────

    [Fact]
    public void The_census_sees_each_shape_it_claims()
    {
        var testAsm = typeof(ServerConnectionPasswordWriteCensusTests).Assembly;
        var types = I1ConfigStoreAnalyzer.TypesOf(testAsm).Where(t => Census.IsInside(t, typeof(Specimens))).ToList();
        var writes = Census.Walk(types, new[] { Setter() }, NoPassThrough, null);
        var reads = Census.Walk(types, new[] { Getter() }, NoPassThrough, null);
        foreach (var s in writes.Sites) _out.WriteLine("SPECIMEN WRITER " + s);

        var owners = new HashSet<string>(writes.Sites.Select(s => s.Owner), StringComparer.Ordinal);
        foreach (var seen in new[] { "Initializer", "PlainAssignment", "InLambda", "AfterAwait", "CopyWithRead", "CopyWithoutRead" })
            owners.Contains(S(seen)).Should().BeTrue($"specimen {seen} writes ServerConnection.Password and must be SEEN, "
                + "folded into the method that declares it. WHAT TO CHECK: the setter seed, an object initializer's setter "
                + "call, and the lambda and state-machine folding in Census.OwnerOf.");
        owners.Contains(S("ReadsOnly")).Should().BeFalse("specimen ReadsOnly only reads the password and must not be "
            + "listed as a writer.");

        var stale = Census.Vanished(SpecimenRegister.Keys, writes.Sites, name => testAsm.GetType(name));
        stale.Should().Contain(S("Vanished"), "a registered writer that no longer writes must be reported stale.");
        stale.Should().NotContain(S("CopyWithRead"), "a registered writer that still writes must not be reported stale.");

        var readers = new HashSet<string>(reads.Sites.Select(s => s.Owner), StringComparer.Ordinal);
        readers.Contains(S("CopyWithRead")).Should().BeTrue("specimen CopyWithRead reads another record's Password and "
            + "the getter walk must see it.");
        readers.Contains(S("CopyWithoutRead")).Should().BeFalse("specimen CopyWithoutRead assigns a literal and must "
            + "fail the copy check.");
    }

    private static string S(string name) => typeof(Specimens).FullName + "." + name;

    private static readonly Dictionary<string, Entry> SpecimenRegister = new(StringComparer.Ordinal)
    {
        [S("CopyWithRead")] = new(Kind.Copy, "specimen: clean"),
        [S("CopyWithoutRead")] = new(Kind.Copy, "specimen: no getter read"),
        [S("Vanished")] = new(Kind.Copy, "specimen: registered, writes nothing"),
    };

    /// <summary>Specimens for the controls above. Never invoked; only their IL is read.</summary>
    private static class Specimens
    {
        internal static ServerConnection Initializer(string v) => new() { ServerNames = "s", Password = v };

        internal static void PlainAssignment(ServerConnection c, string v) { c.Password = v; }

        internal static Action<ServerConnection> InLambda(string v) => c => c.Password = v;

        internal static async Task AfterAwait(ServerConnection c, string v)
        {
            await Task.Yield();
            c.Password = v;
        }

        internal static void CopyWithRead(ServerConnection to, ServerConnection from) { to.Password = from.Password; }

        internal static void CopyWithoutRead(ServerConnection to) { to.Password = "specimen-literal"; }

        internal static string? ReadsOnly(ServerConnection c) => c.Password;

        internal static void Vanished(ServerConnection c) { c.ServerNames = "s"; }
    }
}
