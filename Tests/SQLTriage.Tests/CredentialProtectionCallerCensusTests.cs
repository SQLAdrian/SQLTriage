/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// secret with an empty or unreadable value because protection failed, and no credential that
/// <see cref="CredentialProtector"/> stores is written under DPAPI CurrentUser. LicenseService and
/// DpapiKeyStore wrap KEY MATERIAL, not a stored credential, under CurrentUser by an earlier ruling,
/// and this census says nothing about those.
///
/// <para><b>Why a census.</b> <see cref="CredentialProtector.Encrypt"/> now throws
/// <see cref="CredentialProtectionException"/> instead of falling back to CurrentUser or returning "".
/// That is safe only where every caller does something deliberate with the refusal: a save a person is
/// waiting on shows it and stores nothing new; a background or load-time path keeps the value it had and
/// logs the store and field. Until this lane about 27 sites (a character scan's floor) assigned the
/// result straight into a stored field. So this class enumerates every product method that calls the
/// protection API from the compiled IL, directly or through a method that passes the refusal on, and
/// checks each against <see cref="Register"/>.</para>
///
/// <para><b>How.</b> A structural walk on <see cref="I1ConfigStoreAnalyzer"/>'s decoder: every
/// <c>call</c>, <c>callvirt</c>, <c>newobj</c>, <c>ldftn</c> and <c>ldvirtftn</c> whose resolved target
/// is <see cref="CredentialProtector.Encrypt"/>, <see cref="CredentialProtector.EncryptWith"/>, or a
/// registered pass-through (such as <see cref="ServerConnection.SetPassword"/>). A compiler-generated
/// state machine or lambda is folded into the method that declares it. An interactive or background
/// caller must have a catch of the registered type whose try region covers the call's IL offset, read
/// from the method body's exception-handling clauses. In an async method the builder's own outermost
/// catch of <see cref="Exception"/> never counts.</para>
///
/// <para><b>Blind spots, declared.</b> (1) A delegate: an <c>ldftn</c> of the API is found as a caller,
/// but a catch around the later invocation is not seen, so such a caller must be a pass-through or
/// fail. (2) Reflection. (3) Code the profile does not compile: an entry whose type is absent is printed
/// NOT COMPILED, not asserted. (4) WHAT a catch does. The census proves a catch is there; the behaviour
/// (nothing stored, the old value kept) is pinned by <c>CredentialProtectionFailureTests</c>. Pins no
/// number: every assertion is a presence, an emptiness or a boolean, which is why it sits on
/// a <see cref="PinsNoProductNumberAttribute"/> mark for <c>ProductCountGuardCensusTests</c>. (5) A <see cref="Kind.Converter"/>'s OWN
/// callers. The walk extends its API set through <see cref="Kind.PassThrough"/> only (the growth step
/// in <c>Census.Walk</c>), so the three method-group references to
/// <c>PortalPublishRunner.ProtectIntakeSas</c> (PortalPublishRunner twice, PortalServiceRegistration
/// once) are never enumerated as callers. What each does with the "" it answers is listed BY HAND in
/// that entry's Handling text, not measured here. Enumerating a Converter's callers structurally is
/// unbuilt.</para>
/// </summary>
// Walks the product IL (on I1ConfigStoreAnalyzer's decoder) for every caller of the credential
// protection API, direct or through a registered pass-through, and reads each caller's exception
// clauses (lane sweep2-sec1). Every assertion is a presence, an emptiness or a boolean: the seeds
// resolve, the callers found are non-empty, the always-compiled callers are present, the
// unclassified, vanished and unhandled lists are empty, no product code calls the test seam, no
// Protect call in CredentialProtector passes CurrentUser, and each specimen is or is not flagged.
// Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that the API seeds resolve, that the callers found are non-empty and "
    + "include the always-compiled ones, that the unclassified, vanished, unhandled, seam-caller and "
    + "CurrentUser-scope lists are empty, plus specimen presence checks. The pass count is printed "
    + "and only compared against its cap as a boolean. Nothing frozen, nothing to invalidate.")]
public sealed class CredentialProtectionCallerCensusTests
{
    private readonly ITestOutputHelper _out;
    public CredentialProtectionCallerCensusTests(ITestOutputHelper output) => _out = output;

    internal enum Kind
    {
        /// <summary>A person is waiting on this save: it shows the refusal and stores nothing new.</summary>
        Interactive,
        /// <summary>No person: it keeps the value it had and logs the store and field, never the value.</summary>
        Background,
        /// <summary>Lets the refusal through; its own callers are enumerated and checked in turn.</summary>
        PassThrough,
        /// <summary>Turns the refusal into a refusal VALUE its callers already refuse to store.</summary>
        Converter,
    }

    internal sealed record Entry(Kind Kind, Type? Catch, string Handling);

    private static Entry Typed(Kind kind, string handling) => new(kind, typeof(CredentialProtectionException), handling);

    /// <summary>
    /// Every product method that calls the protection API, keyed <c>DeclaringType.FullName.Method</c>, with
    /// how it handles a refusal. Lane sweep2-sec1 walked each one and wrote the handling it has.
    /// </summary>
    private static readonly Dictionary<string, Entry> Register = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Models.ServerConnection.SetPassword"] = new(Kind.PassThrough, null,
            "computes the protected value before it assigns Password, so a refusal leaves Password as it was"),
        // Lane servers-edit-save-drops-password-and-hassqlwatch: the dialog's save-time password rule.
        ["SQLTriage.Data.Models.ServerConnection.ApplyDialogPassword"] = new(Kind.PassThrough, null,
            "computes nothing itself; a refusal from SetPassword propagates to SaveConnection's catch"),
        ["SQLTriage.Pages.Servers.SaveConnection"] = Typed(Kind.Interactive,
            "shows the refusal; UpdateConnection and AddConnection are never reached"),
        // Lane onboarding-stores-plaintext-sql-password: onboarding's first server now protects the SQL password.
        ["SQLTriage.Pages.Onboarding.BuildFirstConnection"] = new(Kind.PassThrough, null,
            "builds the record and lets SetPassword's refusal through before the record exists for anyone to store"),
        ["SQLTriage.Pages.Onboarding.ConfirmAndConnect"] = Typed(Kind.Interactive,
            "shows 'Instance not added' with the refusal; AddConnection is never reached and no settings file is written"),
        ["SQLTriage.Data.ServerConnectionManager.LoadConnections"] = Typed(Kind.Background,
            "the load-time plaintext migration keeps the legacy password it loaded and logs the path, id and field"),
        ["SQLTriage.Data.CredentialPorter.Import"] = new(Kind.PassThrough, null,
            "throws out of Import before any connection is returned, so nothing from the bundle is added"),
        ["SQLTriage.Pages.Settings.ImportCredentials"] = new(Kind.Interactive, typeof(Exception),
            "its existing catch shows 'Import failed:' and the refusal's message. Settings.razor.cs is outside "
            + "lane sweep2-sec1's lock, so no typed catch was added"),
        // Lane bundle-alert-channels-and-sealed-secrets (S1/S2): the ONE sealer for [StoredSecret] fields replaced
        // NotificationChannelService.SealForStore and RbacService.EncryptSecrets (both removed), and its load-time shape
        // re-seals a plain-text secret at the first load. StoredSecretCensusTests, StoredSecretResealAtLoadTests.
        ["SQLTriage.Data.StoredSecretSealer.Seal"] = new(Kind.PassThrough, null,
            "assigns a field only after Encrypt returns, so a refusal leaves the value as it was; logs the store, file "
            + "and field (never the value), then lets the refusal through"),
        ["SQLTriage.Data.StoredSecretSealer.ResealAtLoad"] = Typed(Kind.Background,
            "the load-time re-seal: seals a COPY, so on a refusal nothing is swapped in, memory and disk keep the values "
            + "they loaded, and it logs the store, file and fields, never a value"),
        ["SQLTriage.Data.Services.NotificationChannelService.SaveConfig"] = Typed(Kind.Interactive,
            "returns RefusedValueNotProtectable before the file is written; UpdateConfig and UpdateAlertWindows "
            + "roll back, and AlertingConfig shows it"),
        ["SQLTriage.Pages.AlertingConfig.TrySaveConfig"] = Typed(Kind.Interactive,
            "shows the refusal before the channel service is asked to write"),
        ["SQLTriage.Data.Services.RbacService.UpdateConfigCore"] = Typed(Kind.Interactive,
            "returns RefusedValueNotProtectable before _config or the file changes"),
        ["SQLTriage.Data.Services.AzureBlobExportService.SaveToConfig"] = new(Kind.PassThrough, null,
            "protects both values before the file is read, logs the field, then rethrows"),
        // Lane service-first-U6: the legacy SQLDBA.ORG default-token migration and the switch to the default drop.
        ["SQLTriage.Data.Services.AzureBlobExportService.LoadConfiguration"] = Typed(Kind.Background,
            "the legacy-token migration keeps the in-memory marker and the file keeps the values it had; logs the cause, "
            + "never a value"),
        // Lane bundle-alert-channels-and-sealed-secrets fix round 1 (GATE-2, option (i)): the load-time re-seal of a
        // plain-text file credential rewrites ONLY ConnectionString and SasToken in the file's own JSON (it no longer
        // goes through SaveToConfig, which rewrote the whole section). StoredSecretResealAtLoadTests.
        ["SQLTriage.Data.Services.AzureBlobExportService.ResealFileCredentials"] = Typed(Kind.Background,
            "assigns each sealed value into the parsed JSON only after Encrypt returns and writes nothing on a refusal, "
            + "so the file keeps the values it had; logs the field and the cause, never a value"),
        ["SQLTriage.Data.Services.AzureBlobExportService.UseSqldbaDefault"] = new(Kind.PassThrough, null,
            "lets the refusal through; nothing is applied before the write returns"),
        ["SQLTriage.Pages.Settings.ApplySqldbaDefaults"] = Typed(Kind.Interactive,
            "the consent modal's Accept: shows 'Failed to save:' with the redacted refusal; the page keeps its mode"),
        ["SQLTriage.Pages.Settings.SaveAzureConfig"] = new(Kind.Interactive, typeof(Exception),
            "its existing catch shows 'Failed to save:' and the refusal's message. Settings.razor.cs is outside "
            + "lane sweep2-sec1's lock, so no typed catch was added"),
        ["SQLTriage.Data.Services.Portal.PortalPublishRunner.ProtectIntakeSas"] = Typed(Kind.Converter,
            "answers \"\", which SaveIntakeSas, ReprotectPlaintextIntakeSas and PortalEnrolmentService all refuse to store"),
    };

    /// <summary>Callers every profile compiles: the haystack floor.</summary>
    private static readonly string[] AlwaysCompiled =
    {
        "SQLTriage.Data.Models.ServerConnection.SetPassword",
        "SQLTriage.Data.ServerConnectionManager.LoadConnections",
        "SQLTriage.Pages.Servers.SaveConnection",
        "SQLTriage.Data.Services.RbacService.UpdateConfigCore",
    };

    private static MethodBase[] ApiSeeds() => new MethodBase[]
    {
        typeof(CredentialProtector).GetMethod(nameof(CredentialProtector.Encrypt), BindingFlags.Public | BindingFlags.Static)!,
        typeof(CredentialProtector).GetMethod(nameof(CredentialProtector.EncryptWith), BindingFlags.NonPublic | BindingFlags.Static)!,
    };

    // ── 1. THE census ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_caller_of_the_protection_API_is_classified_and_catches_the_refusal()
    {
        var product = typeof(CredentialProtector).Assembly;
        var seeds = ApiSeeds();
        seeds.Should().NotContainNulls("the census seeds are CredentialProtector.Encrypt and EncryptWith. WHAT TO "
            + "CHECK: whether either was renamed or moved, and what the analyser should now treat as the API.");

        var walk = Census.Walk(I1ConfigStoreAnalyzer.TypesOf(product), seeds, Lookup(Register), typeof(CredentialProtector));
        _out.WriteLine($"PRODUCT: {product.Location}");
        _out.WriteLine($"WALK: methods with IL seen={walk.MethodsSeen} passes={walk.Passes} (cap {Census.PassCap}) converged={walk.Converged}");
        foreach (var s in walk.Sites.OrderBy(s => s.Owner, StringComparer.Ordinal).ThenBy(s => s.Offset))
            _out.WriteLine($"CALLER {s} [{(Register.TryGetValue(s.Owner, out var e) ? e.Kind.ToString() : "UNCLASSIFIED")}]");

        var absent = Census.NotCompiled(Register.Keys, name => product.GetType(name));
        foreach (var k in absent) _out.WriteLine("NOT COMPILED IN THIS PROFILE: " + k);

        walk.Converged.Should().BeTrue("the pass-through fixpoint must settle inside the pass cap, or callers of the "
            + "last pass-through found were never enumerated. WHAT TO CHECK: a chain of pass-throughs deeper than "
            + "the cap, or a pass-through that calls itself.");
        walk.Sites.Should().NotBeEmpty("the product calls CredentialProtector.Encrypt in several places, so an empty "
            + "result means the walk is blind. WHAT TO CHECK: the decoder, the token resolution and the seeds.");
        foreach (var known in AlwaysCompiled)
            walk.Sites.Any(s => s.Owner == known).Should().BeTrue(
                $"{known} is compiled in every profile and calls the protection API; not finding it means the walk "
                + "cannot see a caller it must see. WHAT TO CHECK: whether the call moved (it would then be listed as "
                + "UNCLASSIFIED above), the state-machine and lambda folding broke, or the secret is no longer "
                + "protected before it is stored, which is the defect.");

        var unclassified = walk.Sites.Where(s => !Register.ContainsKey(s.Owner)).Select(s => s.ToString()).ToList();
        unclassified.Should().BeEmpty(
            "these product methods call the credential protection API and nobody has decided what they do when "
            + "it refuses: " + string.Join(" | ", unclassified) + ". Since lane sweep2-sec1, "
            + "CredentialProtector.Encrypt throws CredentialProtectionException instead of returning a value. WHAT "
            + "TO CHECK, for each: a save a person is waiting on must catch it, show the message and store nothing "
            + "new; a background or load-time path must catch it, keep the value it had, and log the store and "
            + "field (never the value); a method that only passes it on is checked through its own callers. "
            + "Then record the handling you verified in this class's register.");

        var vanished = Census.Vanished(Register.Keys, walk.Sites, name => product.GetType(name));
        vanished.Should().BeEmpty(
            "these registered callers exist in this build and no longer call the protection API: "
            + string.Join(" | ", vanished) + ". WHAT TO CHECK: whether the call moved to another method (it is then "
            + "listed as UNCLASSIFIED) or the secret is no longer protected before it is stored, which is the defect.");

        var unhandled = Census.Unhandled(walk.Sites, Lookup(Register));
        foreach (var u in unhandled) _out.WriteLine("UNHANDLED " + u);
        unhandled.Should().BeEmpty(
            "these calls to the protection API have no catch of the registered type around them: "
            + string.Join(" | ", unhandled) + ". A refusal there escapes: in a Blazor handler it takes the circuit "
            + "down, and at load it fails the whole store. WHAT TO CHECK: whether the try moved, or the call moved "
            + "out of it, and what the method now does when the value cannot be protected.");
    }

    // ── 2. The seam stays a test seam ────────────────────────────────────────────────────────────

    [Fact]
    public void No_product_code_overrides_the_primary_protection()
    {
        var product = typeof(CredentialProtector).Assembly;
        var seam = typeof(CredentialProtector).GetMethod(nameof(CredentialProtector.OverridePrimaryForThisAsyncFlow),
            BindingFlags.NonPublic | BindingFlags.Static);
        seam.Should().NotBeNull("the seam is CredentialProtector.OverridePrimaryForThisAsyncFlow. WHAT TO CHECK: its name.");

        var walk = Census.Walk(I1ConfigStoreAnalyzer.TypesOf(product), new[] { seam! }, _ => null, typeof(CredentialProtector));
        walk.MethodsSeen.Should().BeTrue("the walk must have read product IL before an empty result means anything.");
        foreach (var s in walk.Sites) _out.WriteLine("SEAM CALLER " + s);
        walk.Sites.Select(s => s.ToString()).Should().BeEmpty(
            "product code calls the test seam that replaces the primary protection. It exists so a test can make "
            + "protection fail; product code that calls it can replace machine-scope encryption for a whole async "
            + "flow. WHAT TO CHECK: why the call is there. It should not be.");
    }

    // ── 3. No CurrentUser write in the protector ─────────────────────────────────────────────────

    [Fact]
    public void No_credential_protector_write_uses_CurrentUser_scope()
    {
        var types = I1ConfigStoreAnalyzer.TypesOf(typeof(CredentialProtector).Assembly)
            .Where(t => Census.IsInside(t, typeof(CredentialProtector)));
        var (calls, offenders) = Census.ProtectScopes(types);
        foreach (var c in calls) _out.WriteLine("SCOPE Protect call " + c);

        calls.Should().NotBeEmpty("CredentialProtector wraps its AES key with ProtectedData.Protect, so finding no "
            + "Protect call means the walk is blind. WHAT TO CHECK: the decoder and the resolved declaring type.");
        offenders.Should().BeEmpty(
            "a ProtectedData.Protect call in CredentialProtector does not pass LocalMachine as a constant: "
            + string.Join(" | ", offenders) + ". A CurrentUser wrap can be read only by the Windows account that "
            + "wrote it, so the installed service reads it back empty (ruled 2026-09-22, lane sweep2-sec1). WHAT "
            + "TO CHECK: whether a fallback to DPAPI CurrentUser came back, or the scope is now passed in from "
            + "somewhere this walk cannot prove.");
    }

    // ── 4. The instrument's own controls ─────────────────────────────────────────────────────────

    [Fact]
    public void The_census_sees_each_shape_it_claims()
    {
        var testAsm = typeof(CredentialProtectionCallerCensusTests).Assembly;
        var types = I1ConfigStoreAnalyzer.TypesOf(testAsm).Where(t => Census.IsInside(t, typeof(Specimens))).ToList();
        var walk = Census.Walk(types, ApiSeeds(), Lookup(SpecimenRegister), null);
        foreach (var s in walk.Sites) _out.WriteLine("SPECIMEN CALLER " + s);
        var unhandled = Census.Unhandled(walk.Sites, Lookup(SpecimenRegister));
        foreach (var u in unhandled) _out.WriteLine("SPECIMEN UNHANDLED " + u);
        var unclassified = walk.Sites.Where(s => !SpecimenRegister.ContainsKey(s.Owner)).Select(s => s.Owner).ToList();
        var vanished = Census.Vanished(SpecimenRegister.Keys, walk.Sites, name => testAsm.GetType(name));
        var (scopeCalls, scopeOffenders) = Census.ProtectScopes(types);

        string Flagged(string name) => string.Join(" | ", unhandled.Where(u => u.StartsWith(S(name) + " ", StringComparison.Ordinal)));

        foreach (var red in new[] { "Unhandled", "GenericCatchOnly", "CallAfterTry", "AsyncWithOnlyTheBuildersCatch", "CallsThePassThroughWithNoCatch" })
            Flagged(red).Should().NotBeEmpty($"specimen {red} has no catch of the registered type around its call and "
                + "must be flagged. WHAT TO CHECK: Census.Unhandled, and for the async specimen the rule that the "
                + "state machine builder's outermost catch never counts.");
        foreach (var green in new[] { "TypedCatch", "AsyncTypedCatch" })
        {
            walk.Sites.Any(s => s.Owner == S(green)).Should().BeTrue($"specimen {green} calls the API and must be SEEN, "
                + "folded into the method that declares it. WHAT TO CHECK: the state-machine folding in Census.OwnerOf.");
            Flagged(green).Should().BeEmpty($"specimen {green} catches the refusal around its call and must stay clean.");
        }
        unclassified.Should().Contain(S("MethodGroup"), "a method group of Encrypt is an ldftn, and the census must see "
            + "it as a caller. WHAT TO CHECK: that ldftn is among the opcodes Census.Walk reads.");
        vanished.Should().Contain(S("Vanished"), "a registered method that no longer calls the API must be reported.");
        scopeCalls.Any(c => c.StartsWith(S("ScopeLocalMachine") + " ", StringComparison.Ordinal)).Should().BeTrue(
            "the LocalMachine specimen's Protect call must be seen.");
        scopeOffenders.Any(o => o.StartsWith(S("ScopeCurrentUser") + " ", StringComparison.Ordinal)).Should().BeTrue(
            "a CurrentUser Protect call must be flagged. WHAT TO CHECK: Census.ProtectScopes' reading of the scope constant.");
        scopeOffenders.Any(o => o.StartsWith(S("ScopeLocalMachine") + " ", StringComparison.Ordinal)).Should().BeFalse(
            "a LocalMachine Protect call must stay clean.");
    }

    private static string S(string name) => typeof(Specimens).FullName + "." + name;

    private static readonly Dictionary<string, Entry> SpecimenRegister = new(StringComparer.Ordinal)
    {
        [S("Unhandled")] = Typed(Kind.Background, "specimen: must be flagged"),
        [S("TypedCatch")] = Typed(Kind.Background, "specimen: clean"),
        [S("GenericCatchOnly")] = Typed(Kind.Background, "specimen: a catch of Exception is not the registered type"),
        [S("CallAfterTry")] = Typed(Kind.Interactive, "specimen: the call is outside the try"),
        [S("AsyncTypedCatch")] = Typed(Kind.Interactive, "specimen: clean, through a state machine"),
        [S("AsyncWithOnlyTheBuildersCatch")] = new(Kind.Interactive, typeof(Exception), "specimen: only the builder's catch"),
        [S("PassesItOn")] = new(Kind.PassThrough, null, "specimen: a pass-through"),
        [S("CallsThePassThroughWithNoCatch")] = Typed(Kind.Background, "specimen: reached only through the pass-through"),
        [S("Vanished")] = Typed(Kind.Background, "specimen: registered, calls nothing"),
    };

    private static Func<string, Entry?> Lookup(Dictionary<string, Entry> register) =>
        key => register.TryGetValue(key, out var e) ? e : null;

    /// <summary>Specimens for the controls above. Never invoked; only their IL is read.</summary>
    private static class Specimens
    {
        internal static string Unhandled(string v) => CredentialProtector.Encrypt(v);

        internal static string TypedCatch(string v)
        {
            try { return CredentialProtector.Encrypt(v); }
            catch (CredentialProtectionException) { return v; }
        }

        internal static string GenericCatchOnly(string v)
        {
            try { return CredentialProtector.Encrypt(v); }
            catch (Exception) { return v; }
        }

        internal static string CallAfterTry(string v)
        {
            try { v = v.Trim(); }
            catch (CredentialProtectionException) { v = "x"; }
            return CredentialProtector.Encrypt(v);
        }

        internal static async Task<string> AsyncTypedCatch(string v)
        {
            try
            {
                await Task.Yield();
                return CredentialProtector.Encrypt(v);
            }
            catch (CredentialProtectionException) { return v; }
        }

        internal static async Task<string> AsyncWithOnlyTheBuildersCatch(string v)
        {
            await Task.Yield();
            return CredentialProtector.Encrypt(v);
        }

        internal static string PassesItOn(string v) => CredentialProtector.Encrypt(v);

        internal static string CallsThePassThroughWithNoCatch(string v) => PassesItOn(v);

        internal static Func<string?, string> MethodGroup() => CredentialProtector.Encrypt;

        internal static string Vanished(string v) => v;

        internal static byte[] ScopeCurrentUser(byte[] b) => ProtectedData.Protect(b, null, DataProtectionScope.CurrentUser);

        internal static byte[] ScopeLocalMachine(byte[] b) => ProtectedData.Protect(b, null, DataProtectionScope.LocalMachine);
    }

    // ── The walk ──────────────────────────────────────────────────────────────────────────────────

    internal static class Census
    {
        internal const int PassCap = 10;

        internal sealed record Site(string Owner, MethodBase OwnerMethod, MethodBase Holder, int Offset, string Op, string Callee)
        {
            public override string ToString() => $"{Owner} IL_{Offset:X4} {Op} {Callee}";
        }

        internal sealed record WalkResult(List<Site> Sites, bool MethodsSeen, int Passes, bool Converged);

        private static readonly HashSet<short> CallOps = new()
        {
            OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Newobj.Value, OpCodes.Ldftn.Value, OpCodes.Ldvirtftn.Value,
        };

        internal static bool IsInside(Type t, Type outer)
        {
            for (var cur = t; cur != null; cur = cur.DeclaringType)
                if (cur == outer) return true;
            return false;
        }

        private static string KeyOf(MethodBase m) => (m.DeclaringType?.FullName ?? "?") + "." + m.Name;

        private static string ApiKey(MethodBase m) => m.Module.ModuleVersionId.ToString("N") + ":" + m.MetadataToken;

        private static string Describe(MethodBase m) => (m.DeclaringType?.Name ?? "?") + "." + m.Name;

        private static Dictionary<Type, MethodBase> StateMachines(IEnumerable<Type> types)
        {
            var map = new Dictionary<Type, MethodBase>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    try
                    {
                        var a = m.GetCustomAttribute<AsyncStateMachineAttribute>();
                        if (a?.StateMachineType != null) map[a.StateMachineType] = m;
                        var i = m.GetCustomAttribute<IteratorStateMachineAttribute>();
                        if (i?.StateMachineType != null) map[i.StateMachineType] = m;
                    }
                    catch { }
                }
            return map;
        }

        /// <summary>
        /// The method a person wrote: a state machine's MoveNext folds into the async method that declares
        /// it, and a lambda or local function (named <c>&lt;Owner&gt;b__N</c> or <c>&lt;Owner&gt;g__Name|N</c>
        /// by the compiler) into its enclosing method.
        /// </summary>
        internal static MethodBase OwnerOf(MethodBase m, IReadOnlyDictionary<Type, MethodBase> machines)
        {
            for (var depth = 0; depth < 8; depth++)
            {
                var t = m.DeclaringType;
                if (t == null) return m;
                if (machines.TryGetValue(t, out var sm)) { m = sm; continue; }
                if (m.Name.StartsWith("<", StringComparison.Ordinal))
                {
                    var close = m.Name.IndexOf('>');
                    if (close > 1)
                    {
                        var ownerName = m.Name.Substring(1, close - 1);
                        var host = t;
                        while (host.DeclaringType != null && host.IsDefined(typeof(CompilerGeneratedAttribute), false))
                            host = host.DeclaringType;
                        var owner = I1ConfigStoreAnalyzer.DeclaredMethods(host).FirstOrDefault(x => x.Name == ownerName);
                        if (owner != null && owner != m) { m = owner; continue; }
                    }
                }
                return m;
            }
            return m;
        }

        internal static WalkResult Walk(IEnumerable<Type> types, IEnumerable<MethodBase> seeds,
                                        Func<string, Entry?> classify, Type? skip)
        {
            var typeList = types.Where(t => skip == null || !IsInside(t, skip)).ToList();
            var machines = StateMachines(typeList);
            var bodies = new List<(MethodBase M, List<I1ConfigStoreAnalyzer.Instr> Code)>();
            foreach (var t in typeList)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    bodies.Add((m, I1ConfigStoreAnalyzer.Decode(il)));
                }

            var api = new HashSet<string>(seeds.Select(ApiKey), StringComparer.Ordinal);
            var sites = new List<Site>();
            var passes = 0;
            var converged = false;
            while (passes < PassCap)
            {
                passes++;
                sites = new List<Site>();
                foreach (var (m, code) in bodies)
                    foreach (var ins in code)
                    {
                        if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
                        var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                        if (callee == null || !api.Contains(ApiKey(callee))) continue;
                        var owner = OwnerOf(m, machines);
                        sites.Add(new Site(KeyOf(owner), owner, m, ins.Offset, ins.Op.Name ?? "?", Describe(callee)));
                    }

                var grew = false;
                foreach (var s in sites)
                    if (classify(s.Owner)?.Kind == Kind.PassThrough && api.Add(ApiKey(s.OwnerMethod)))
                        grew = true;
                if (!grew) { converged = true; break; }
            }
            return new WalkResult(sites, bodies.Count > 0, passes, converged);
        }

        internal static List<string> NotCompiled(IEnumerable<string> keys, Func<string, Type?> typeOf) =>
            keys.Where(k => typeOf(k.Substring(0, k.LastIndexOf('.'))) == null).OrderBy(k => k, StringComparer.Ordinal).ToList();

        internal static List<string> Vanished(IEnumerable<string> keys, IEnumerable<Site> sites, Func<string, Type?> typeOf)
        {
            var owners = new HashSet<string>(sites.Select(s => s.Owner), StringComparer.Ordinal);
            return keys.Where(k => typeOf(k.Substring(0, k.LastIndexOf('.'))) != null && !owners.Contains(k))
                       .OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Every call site of an interactive, background or converter caller that no catch of the
        /// registered type covers. The try region is read from the holding method's exception-handling
        /// clauses. In an async state machine the builder's own outermost catch of Exception is excluded.
        /// </summary>
        internal static List<string> Unhandled(IEnumerable<Site> sites, Func<string, Entry?> classify)
        {
            var offenders = new List<string>();
            foreach (var s in sites)
            {
                var e = classify(s.Owner);
                if (e == null || e.Kind == Kind.PassThrough || e.Catch == null) continue;

                IList<ExceptionHandlingClause> clauses;
                try { clauses = s.Holder.GetMethodBody()?.ExceptionHandlingClauses ?? new List<ExceptionHandlingClause>(); }
                catch { clauses = new List<ExceptionHandlingClause>(); }

                var typed = clauses.Where(c => c.Flags == ExceptionHandlingClauseOptions.Clause).ToList();
                if (typeof(IAsyncStateMachine).IsAssignableFrom(s.Holder.DeclaringType))
                {
                    var builders = typed.Where(c => c.CatchType == typeof(Exception)).OrderByDescending(c => c.TryLength).Take(1).ToList();
                    typed = typed.Except(builders).ToList();
                }

                var covered = typed.Any(c => c.CatchType == e.Catch
                                             && c.TryOffset <= s.Offset && s.Offset < c.TryOffset + c.TryLength);
                if (!covered)
                    offenders.Add($"{s} (registered {e.Kind}; needs a catch of {e.Catch.Name} around this call)");
            }
            return offenders;
        }

        /// <summary>
        /// Every <c>ProtectedData.Protect</c> call in <paramref name="types"/>, and those whose scope argument,
        /// the last one pushed, is not the constant LocalMachine (<c>ldc.i4.1</c>; CurrentUser is
        /// <c>ldc.i4.0</c>).
        /// </summary>
        internal static (List<string> Calls, List<string> Offenders) ProtectScopes(IEnumerable<Type> types)
        {
            var calls = new List<string>();
            var offenders = new List<string>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    for (var i = 0; i < code.Count; i++)
                    {
                        var ins = code[i];
                        if (ins.Op.OperandType != OperandType.InlineMethod) continue;
                        var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                        if (callee?.DeclaringType?.FullName != "System.Security.Cryptography.ProtectedData"
                            || callee.Name != "Protect") continue;
                        var label = $"{KeyOf(m)} IL_{ins.Offset:X4}";
                        calls.Add(label);
                        var prev = i > 0 ? code[i - 1] : null;
                        if (prev == null || prev.Op.Value != OpCodes.Ldc_I4_1.Value)
                            offenders.Add(label + " scope pushed by " + (prev?.Op.Name ?? "nothing"));
                    }
                }
            return (calls, offenders);
        }
    }
}
