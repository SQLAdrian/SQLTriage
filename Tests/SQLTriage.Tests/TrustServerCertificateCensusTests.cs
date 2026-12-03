/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-8g (U8 C10, N2 a): a new connection validates the server certificate. No product code makes a connection skip
/// that validation by a CONSTANT: no constant true reaches any "trust the certificate" sink, and no constant turns
/// encryption off, except inside <see cref="ServerCertificateTrust"/> (where ONLY <see cref="ServerCertificateTrust.Grant"/>
/// may set the flag to a constant true).
///
/// <para>The arms, over EVERY method body of the product assembly (R6 / SA-21 / SB-21; widened 2026-11-13 by lane
/// bundle-census-blind-spots M1 for U8 stage-3 gate G1-02, G1-03 and G1-04). A "constant source" is
/// <see cref="InjectedServiceIl.ConstSource"/>: <c>ldc.i4.1</c> / <c>ldc.i4.s 1</c> / <c>ldc.i4 1</c>; a <c>dup</c> whose
/// own input is one; an <c>ldloc</c> of a local whose EVERY store is one (a flag that is false until an argument sets
/// it, the CLI's --trust-server-certificate local, is operator input, not a constant; a local whose address is taken is
/// not); a <c>Nullable&lt;bool&gt;.GetValueOrDefault(bool)</c> whose argument is one (<c>flag ?? true</c>). The value
/// at each sink is found by <see cref="InjectedServiceIl.ArgumentPusher"/>, a backward stack-depth walk, never by
/// looking at the previous instruction. A site the walk cannot resolve (it crosses a branch target, as in
/// <c>c ? true : f</c>) is a fail-closed hit <c>&lt;arm&gt;?</c> unless <see cref="UnresolvedArgumentSites"/> names the
/// method with a reason.</para>
/// <list type="number">
/// <item>Arm 1, STRUCTURE: a constant source reaching a call of any method named <c>set_TrustServerCertificate</c>
///   (ServerConnection, SqlConnectionStringBuilder, any type), directly, through a local, or through a chained
///   assignment (<c>a.T = b.T = true</c> hits BOTH setters). Allowed only in <see cref="ServerCertificateTrust.Grant"/>.</item>
/// <item>Arm 2, STRUCTURE: a constant source reaching an <c>stfld</c> of a field named
///   <c>&lt;TrustServerCertificate&gt;k__BackingField</c> (a property initialiser <c>= true</c>). Allowed nowhere.</item>
/// <item>Arm 1b, STRUCTURE: a constant source bound to ANY parameter named <c>trustServerCertificate</c>
///   (OrdinalIgnoreCase) of a call, callvirt or newobj, named or positional, last or in the middle.</item>
/// <item>Arm 1c, STRUCTURE (reflection): a product parameter named <c>trustServerCertificate</c> whose default value is
///   true.</item>
/// <item>Arm 5, STRUCTURE: encryption switched off through a setter named <c>set_Encrypt</c>: a constant 0 (the bool
///   form of System.Data.SqlClient), <c>SqlConnectionEncryptOption.op_Implicit</c> of a constant 0 (Microsoft.Data.SqlClient's
///   <c>Encrypt = false</c>), or <c>SqlConnectionEncryptOption.Optional</c>; and ANY call of
///   <c>SqlConnectionEncryptOption.Parse</c> or <c>TryParse</c> (fail closed: its text is not known here). An
///   <c>op_Implicit</c> on any other type is never a hit.</item>
/// <item>Arm 3, ⚠ TRIPWIRE, NOT A GUARANTEE (it reads CHARACTERS): an <c>ldstr</c> whose text, lower-cased with whitespace
///   removed, contains <c>trustservercertificate</c> (covers <c>TrustServerCertificate=true</c>, the spaced keyword
///   <c>Trust Server Certificate=</c>, and the builder indexer <c>b["TrustServerCertificate"] = true</c>), outside
///   <see cref="ServerCertificateTrust"/>. Exempt: the literal exactly <c>TrustServerCertificate</c> passed to an
///   <c>IConfiguration.GetValue</c> within three instructions (the global appsettings key read, which is operator
///   configuration, not a constant), and the <see cref="ProseAllowList"/>. A string built at run time defeats it.</item>
/// <item>Arm 6, ⚠ TRIPWIRE, NOT A GUARANTEE (characters): an <c>ldstr</c> whose text, lower-cased with whitespace removed,
///   contains <c>encrypt=false</c>, <c>encrypt=no</c>, <c>encrypt=optional</c> or <c>encrypt=0</c>, or is exactly
///   <c>encrypt</c> (the builder indexer key, <c>b["Encrypt"] = false</c>), outside <see cref="ServerCertificateTrust"/>;
///   exempt by the exact (type, literal) <see cref="EncryptProseAllowList"/>.</item>
/// <item>Arm 4, ⚠ TRIPWIRE (characters): an <c>ldstr</c> containing <c>sql.connection.encrypt</c> anywhere: dbatools'
///   encryption is never switched off (C10.8; PowerShellServiceScriptTests holds the trustcert text).</item>
/// </list>
/// <para><b>NOT SEEN, each a stated limit (critic C11):</b> a constant routed through a FIELD or a PROPERTY
/// (<c>static readonly bool T = true; M(s, T)</c>, <c>bool T =&gt; true;</c>), a METHOD RETURN, REFLECTION
/// (<c>Activator.CreateInstance(typeof(X), cs, true)</c> boxes the argument into an object[]) or a DELEGATE (its Invoke
/// carries no parameter name). Arm 1b names a sink by its PARAMETER NAME, so a parameter that trusts the certificate
/// under another name is not a sink here. Arms 3, 4 and 6 read characters, so a string built at run time defeats
/// them.</para>
/// <para>Existing stored <c>true</c> values in data files are not touched: they are legacy, listed once by the Servers
/// page notice (ServersLegacyTrustNoticeTests). The specimens below, in THIS test assembly, prove each arm fires; a
/// liveness floor proves the scan really reads the product (it must see Grant's own allowed constant).</para>
/// <para>⚠ IL is configuration-specific: this census pins ZERO offenders and a liveness floor, never a count.</para>
/// </summary>
// Lane service-first-u8-stage3 (C10, INV-8g): an IL read that asserts an emptiness and presences only.
[PinsNoProductNumber("pins no number: asserts that the offender list is empty (an emptiness), that Grant's own allowed constant is "
    + "seen (a liveness presence), and that each specimen fires its arm (presences); every hit it prints is information.")]
public class TrustServerCertificateCensusTests
{
    private readonly ITestOutputHelper _out;
    public TrustServerCertificateCensusTests(ITestOutputHelper output) => _out = output;

    internal sealed record Hit(string Arm, string Method, string Detail);

    /// <summary>Arm-3 literals that name the keyword in PROSE, not as a connection-string setting. Each entry is the
    /// declaring (outermost) type and the exact literal.</summary>
    internal static readonly (string Type, string Literal)[] ProseAllowList =
    {
        ("SQLTriage.Data.ConfigurationValidator",
         "TrustServerCertificate is enabled — only use in development/test environments"),
    };

    /// <summary>Arm-6 literals that are prose, not a connection setting (critic C10). Exact (outermost type, literal).</summary>
    internal static readonly (string Type, string Literal)[] EncryptProseAllowList =
    {
        // The focus-area keyword list of the assessment PDF (AssessmentPdf.cs, the "encrypt" keyword beside "tde" and
        // "certificate"): a word matched against finding text, never a connection-string key. Measured 2026-11-13.
        ("SQLTriage.Data.Services.AssessmentPdf", "encrypt"),
    };

    /// <summary>Methods whose argument site the stack walk cannot resolve (arm <c>&lt;arm&gt;?</c>), each with the reason
    /// it is not a constant. Key = <see cref="Key"/>. Empty: measured on the 2026-11-11 Release-full dll, 0 unresolved
    /// sites among 13 setter and 17 trustServerCertificate argument sites (critic C3, C20).</summary>
    internal static readonly Dictionary<string, string> UnresolvedArgumentSites = new(StringComparer.Ordinal);

    [Fact]
    public void Only_ServerCertificateTrust_sets_a_constant_true()
    {
        var hits = Scan(ProductIl.Types(ProductIl.Product));
        var grant = typeof(ServerCertificateTrust).GetMethod(nameof(ServerCertificateTrust.Grant))!;

        var allowed = hits.Where(h => h.Arm == "1" && h.Method == Key(grant)).ToList();
        allowed.Should().NotBeEmpty("liveness: the scan must see Grant's own constant true, or it is not reading the product");

        var offenders = hits.Except(allowed).ToList();
        foreach (var h in offenders) _out.WriteLine($"arm {h.Arm}: {h.Method} :: {h.Detail}");
        offenders.Should().BeEmpty("INV-8g: only ServerCertificateTrust.Grant may set trust to a constant true");
    }

    [Theory]
    [InlineData(nameof(Specimens.DirectConstant), "1")]
    [InlineData(nameof(Specimens.ConstantThroughALocal), "1")]
    [InlineData(nameof(Specimens.BuilderConstant), "1")]
    [InlineData(nameof(Specimens.ConnectionStringLiteral), "3")]
    [InlineData(nameof(Specimens.SpacedKeywordLiteral), "3")]
    [InlineData(nameof(Specimens.IndexerForm), "3")]
    [InlineData(nameof(Specimens.EncryptLiteral), "4")]
    // Lane bundle-census-blind-spots M1 (U8 stage-3 gate G1-02/03/04), the brief's shape rows by number.
    [InlineData(nameof(Specimens.ChainedAssignment), "1")]            // row 3 (G1-04)
    [InlineData(nameof(Specimens.NamedLastArgument), "1b")]           // row 4 (G1-02)
    [InlineData(nameof(Specimens.NamedMiddleArgument), "1b")]         // row 5
    [InlineData(nameof(Specimens.ConstructorArgument), "1b")]         // row 6
    [InlineData(nameof(Specimens.ConditionalArgument), "1b?")]        // row 9: unresolved is a fail-closed hit
    [InlineData(nameof(Specimens.ConditionalMiddleArgument), "1b?")]  // fix round 1 FR3: the join is crossed, not the call
    [InlineData(nameof(Specimens.NullableFallbackArgument), "1b")]    // row 9b (?? true)
    [InlineData(nameof(Specimens.GetValueOrDefaultArgument), "1b")]   // row 9b (GetValueOrDefault(true))
    [InlineData(nameof(Specimens.ParameterDefaultTrue), "1c")]        // row 10
    [InlineData(nameof(Specimens.EncryptFalse), "5")]                 // row 11 (G1-03)
    [InlineData(nameof(Specimens.EncryptOptional), "5")]              // row 12
    [InlineData(nameof(Specimens.EncryptParsed), "5")]                // row 13b
    [InlineData(nameof(Specimens.EncryptFalseLiteral), "6")]          // row 14
    [InlineData(nameof(Specimens.EncryptNoLiteral), "6")]             // row 14
    [InlineData(nameof(Specimens.EncryptOptionalLiteral), "6")]       // row 14
    [InlineData(nameof(Specimens.EncryptIndexer), "6")]               // row 15
    public void Each_arm_fires_on_its_specimen(string method, string arm)
    {
        var hits = Scan(new[] { typeof(Specimens) });
        hits.Where(h => h.Method.EndsWith("." + method, StringComparison.Ordinal)).Select(h => h.Arm)
            .Should().Contain(arm);
    }

    [Fact]
    public void The_backing_field_arm_fires_on_an_initialiser_specimen()
    {
        var hits = Scan(new[] { typeof(InitialiserSpecimen) });
        hits.Should().Contain(h => h.Arm == "2");
    }

    [Theory]
    [InlineData(nameof(Specimens.CopiedNotConstant))]
    [InlineData(nameof(Specimens.ConstantFalse))]
    [InlineData(nameof(Specimens.ConfigKeyRead))]
    [InlineData(nameof(Specimens.FlagSetByAnArgument))]
    [InlineData(nameof(Specimens.FlagForArgument))]                   // row 7
    [InlineData(nameof(Specimens.ParameterArgument))]                 // row 8 (argument)
    [InlineData(nameof(Specimens.FieldArgument))]                     // row 8 (field)
    [InlineData(nameof(Specimens.EncryptMandatory))]                  // row 13
    [InlineData(nameof(Specimens.EncryptTrue))]                       // row 13
    [InlineData(nameof(Specimens.EncryptVariable))]                   // row 16
    [InlineData(nameof(Specimens.AddressTakenLocal))]                 // fix round 1 FR5: an ldloca'd local is not a constant
    public void A_non_constant_or_config_key_read_is_not_a_hit(string method)
    {
        Scan(new[] { typeof(Specimens) }).Where(h => h.Method.EndsWith("." + method, StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    /// <summary>Row 3 (G1-04): a chained assignment hits BOTH setters. The two receivers are different types, so the
    /// two hits differ by their detail and each is asserted by presence (this class pins no number).</summary>
    [Fact]
    public void A_chained_assignment_hits_both_setters()
    {
        var details = Scan(new[] { typeof(Specimens) })
            .Where(h => h.Arm == "1" && h.Method.EndsWith("." + nameof(Specimens.ChainedAssignment), StringComparison.Ordinal))
            .Select(h => h.Detail).ToList();
        details.Should().Contain("ServerConnection.set_TrustServerCertificate(true)");
        details.Should().Contain("SqlConnectionStringBuilder.set_TrustServerCertificate(true)");
    }

    // ── the scanner ──────────────────────────────────────────────────────────────────────────────

    private static string Key(MethodBase m) => $"{ProductIl.OuterType(m.DeclaringType!).FullName}.{m.DeclaringType!.Name}.{m.Name}";

    private const string EncryptOption = "Microsoft.Data.SqlClient.SqlConnectionEncryptOption";

    internal static List<Hit> Scan(IEnumerable<Type> types)
    {
        var hits = new List<Hit>();
        foreach (var t in types)
            foreach (var m in ProductIl.Methods(t))
            {
                var outer = ProductIl.OuterType(m.DeclaringType!);
                var insideTrustClass = outer == typeof(ServerCertificateTrust);
                var key = Key(m);

                // Arm 1c: a parameter default of true (reflection, so it needs no body).
                if (!insideTrustClass)
                {
                    ParameterInfo[] ps;
                    try { ps = m.GetParameters(); } catch { ps = Array.Empty<ParameterInfo>(); }
                    foreach (var p in ps)
                        if (string.Equals(p.Name, "trustServerCertificate", StringComparison.OrdinalIgnoreCase)
                            && p.HasDefaultValue && p.DefaultValue is true)
                            hits.Add(new Hit("1c", key, $"parameter {p.Name} = true"));
                }

                var body = InjectedServiceIl.Decode(m);
                if (body is null) continue;
                var ins = body.Ins;

                for (var k = 0; k < ins.Count; k++)
                {
                    var i = ins[k];

                    if (i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt || i.Op == OpCodes.Newobj)
                    {
                        MethodBase? callee = null;
                        try { callee = body.CalleeAt(k); } catch { }
                        if (callee is null) continue;

                        // Arm 1: the setter, value on top of the stack.
                        if (i.Op != OpCodes.Newobj && callee.Name == "set_TrustServerCertificate")
                            AddConst(hits, body, k, 0, 1, "1", key, $"{callee.DeclaringType?.Name}.set_TrustServerCertificate(true)");

                        if (insideTrustClass) continue;

                        // Arm 1b: any argument bound to a parameter named trustServerCertificate.
                        ParameterInfo[] cps;
                        try { cps = callee.GetParameters(); } catch { cps = Array.Empty<ParameterInfo>(); }
                        for (var pi = 0; pi < cps.Length; pi++)
                            if (string.Equals(cps[pi].Name, "trustServerCertificate", StringComparison.OrdinalIgnoreCase))
                                AddConst(hits, body, k, cps.Length - 1 - pi, 1, "1b", key,
                                    $"{callee.DeclaringType?.Name}.{callee.Name}({cps[pi].Name}: true)");

                        // Arm 5: Encrypt switched off.
                        if (i.Op != OpCodes.Newobj && callee.Name == "set_Encrypt")
                        {
                            var p = InjectedServiceIl.ArgumentPusher(body, k, 0);
                            if (p is null)
                                AddUnresolved(hits, "5", key, $"{callee.DeclaringType?.Name}.set_Encrypt(?)");
                            else if (EncryptOff(body, p.Value) is { } why)
                                hits.Add(new Hit("5", key, $"{callee.DeclaringType?.Name}.set_Encrypt({why})"));
                        }
                        if (callee.DeclaringType?.FullName == EncryptOption && (callee.Name == "Parse" || callee.Name == "TryParse"))
                            hits.Add(new Hit("5", key, $"SqlConnectionEncryptOption.{callee.Name} (text not known here: fail closed)"));
                    }

                    if (i.Op == OpCodes.Stfld)
                    {
                        FieldInfo? f = null;
                        try { f = body.FieldAt(k); } catch { }
                        if (f?.Name == "<TrustServerCertificate>k__BackingField")
                            AddConst(hits, body, k, 0, 1, "2", key, $"{f.DeclaringType?.Name} initialiser = true");
                    }

                    if (i.Op == OpCodes.Ldstr)
                    {
                        string? s = null;
                        try { s = m.Module.ResolveString(i.Token); } catch { }
                        if (s is null) continue;

                        if (s.Contains("sql.connection.encrypt", StringComparison.OrdinalIgnoreCase))
                            hits.Add(new Hit("4", key, s));

                        var norm = new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();
                        if (!insideTrustClass && norm.Contains("trustservercertificate")
                            && !IsConfigKeyRead(s, ins, k, m)
                            && !ProseAllowList.Contains((outer.FullName ?? "", s)))
                            hits.Add(new Hit("3", key, s.Length > 120 ? s[..120] + "..." : s));

                        if (!insideTrustClass
                            && (norm == "encrypt" || EncryptOffTexts.Any(x => norm.Contains(x, StringComparison.Ordinal)))
                            && !EncryptProseAllowList.Contains((outer.FullName ?? "", s)))
                            hits.Add(new Hit("6", key, s.Length > 120 ? s[..120] + "..." : s));
                    }
                }
            }
        return hits;
    }

    private static readonly string[] EncryptOffTexts = { "encrypt=false", "encrypt=no", "encrypt=optional", "encrypt=0" };

    /// <summary>A constant-<paramref name="value"/> source at stack depth <paramref name="n"/> before instruction k is a
    /// hit; an unresolved one is a fail-closed <c>&lt;arm&gt;?</c> hit unless <see cref="UnresolvedArgumentSites"/> names
    /// the method.</summary>
    private static void AddConst(List<Hit> hits, InjectedServiceIl.IlBody body, int k, int n, int value, string arm, string key, string detail)
    {
        var p = InjectedServiceIl.ArgumentPusher(body, k, n);
        if (p is null) AddUnresolved(hits, arm, key, detail);
        else if (InjectedServiceIl.ConstSource(body, p, value)) hits.Add(new Hit(arm, key, detail));
    }

    private static void AddUnresolved(List<Hit> hits, string arm, string key, string detail)
    {
        if (!UnresolvedArgumentSites.ContainsKey(key)) hits.Add(new Hit(arm + "?", key, detail + " [argument site not resolved]"));
    }

    /// <summary>Why the value pushed at <paramref name="p"/> switches encryption off, or null.</summary>
    private static string? EncryptOff(InjectedServiceIl.IlBody body, int p)
    {
        if (InjectedServiceIl.ConstSource(body, p, 0)) return "false";
        var op = body.Ins[p].Op;
        if (op != OpCodes.Call && op != OpCodes.Callvirt) return null;
        var c = body.CalleeAt(p);
        if (c?.DeclaringType?.FullName != EncryptOption) return null;
        if (c.Name == "get_Optional") return "Optional";
        if (c.Name == "op_Implicit" && InjectedServiceIl.ConstSource(body, InjectedServiceIl.ArgumentPusher(body, p, 0), 0))
            return "false";
        return null;
    }

    private static bool IsConfigKeyRead(string literal, List<SessionSafetyAnalyzer.Instr> ins, int k, MethodBase m)
    {
        if (literal != "TrustServerCertificate") return false;
        for (var j = k + 1; j < ins.Count && j <= k + 3; j++)
        {
            if (ins[j].Op != OpCodes.Call && ins[j].Op != OpCodes.Callvirt) continue;
            MethodBase? callee = null;
            try { callee = SessionSafetyAnalyzer.Resolve(m.Module, ins[j].Token, m); } catch { }
            if (callee?.Name == "GetValue") return true;
        }
        return false;
    }

    // ── specimens: each proves one arm fires (or does not) ──────────────────────────────────────

#pragma warning disable CS0219, IDE0059
    internal static class Specimens
    {
        public static void DirectConstant(ServerConnection c) => c.TrustServerCertificate = true;

        public static void ConstantThroughALocal(ServerConnection c)
        {
            bool yes = true;
            c.TrustServerCertificate = yes;
        }

        public static string BuilderConstant() =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder { DataSource = "s", TrustServerCertificate = true }.ConnectionString;

        public static string ConnectionStringLiteral(string server) => "Server=" + server + ";TrustServerCertificate=true;";

        public static string SpacedKeywordLiteral(string server) => "Server=" + server + ";Trust Server Certificate = yes;";

        public static string IndexerForm()
        {
            var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder();
            b["TrustServerCertificate"] = true;
            return b.ConnectionString;
        }

        public static string EncryptLiteral() => "Set-DbatoolsConfig -FullName sql.connection.encrypt -Value $false";

        public static void CopiedNotConstant(ServerConnection to, ServerConnection from) =>
            to.TrustServerCertificate = from.TrustServerCertificate;

        public static void FlagSetByAnArgument(ServerConnection c, string[] args)
        {
            var trust = false;
            foreach (var a in args)
                if (a == "--trust") trust = true;
            c.TrustServerCertificate = trust;
        }

        public static void ConstantFalse(ServerConnection c) => c.TrustServerCertificate = false;

        public static bool ConfigKeyRead(Microsoft.Extensions.Configuration.IConfiguration cfg) =>
            Microsoft.Extensions.Configuration.ConfigurationBinder.GetValue<bool>(cfg, "TrustServerCertificate", false);

        // ── lane bundle-census-blind-spots M1: the brief's shape rows ──

        // row 3 (G1-04): `ldc.i4.1; dup; stloc t; callvirt; ldloc t; callvirt`
        public static void ChainedAssignment(ServerConnection a, Microsoft.Data.SqlClient.SqlConnectionStringBuilder b) =>
            a.TrustServerCertificate = b.TrustServerCertificate = true;

        // rows 4-6 (G1-02): a constant true bound to a parameter named trustServerCertificate
        public static void NamedLastArgument(string s) => TrustSink.RunAsync(s, trustServerCertificate: true);

        public static void NamedMiddleArgument(string s) => TrustSink.Middle(s, trustServerCertificate: true, 3);

        public static object ConstructorArgument(string cs) => new TrustSinkFactory(cs, true);

        // row 7: the one trust lookup
        public static void FlagForArgument(SQLTriage.Data.IServerConnectionManager m, string s) =>
            TrustSink.RunAsync(s, trustServerCertificate: ServerCertificateTrust.FlagFor(m, s));

        // row 8: an argument or a field
        public static void ParameterArgument(string s, bool flag) => TrustSink.RunAsync(s, trustServerCertificate: flag);

        public static bool Flag;

        // fix round 1 FR5 (gate GATE-5): a local fed a constant true whose address is taken (ldloca) has a store the walk
        // cannot see, so it is NOT a constant local: no hit. Mutant G1-ldloca turns this row RED.
        public static void AddressTakenLocal(ServerConnection c)
        {
            bool yes = true;
            TakesTheAddress(ref yes);
            c.TrustServerCertificate = yes;
        }

        private static void TakesTheAddress(ref bool value) { }

        public static void FieldArgument(string s) => TrustSink.RunAsync(s, trustServerCertificate: Flag);

        // row 9: a branch target between the push and the call
        public static void ConditionalArgument(string s, bool c, bool f) => TrustSink.RunAsync(s, c ? true : f);

        // fix round 1 FR3 (gate GATE-3): the trust argument NOT last, so the branch join is an instruction the backward
        // walk crosses (the ldc.i4.3 after it), not the call itself: only ArgumentPusher's inner target check makes it
        // unresolved. Mutant G1-innertarget turns this row RED.
        public static void ConditionalMiddleArgument(string s, bool c, bool flag) => TrustSink.Middle(s, c ? flag : true, 3);

        // row 9b: `ldc.i4.1; call Nullable<bool>.GetValueOrDefault(bool)`
        public static void NullableFallbackArgument(string s, bool? flag) => TrustSink.RunAsync(s, flag ?? true);

        public static void GetValueOrDefaultArgument(string s, bool? flag) => TrustSink.RunAsync(s, flag.GetValueOrDefault(true));

        // row 10: a parameter default of true
        public static void ParameterDefaultTrue(string s, bool trustServerCertificate = true) { }

        // rows 11-13b, 16 (G1-03): Encrypt through the builder's setter
        public static string EncryptFalse() =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder { DataSource = "s", Encrypt = false }.ConnectionString;

        public static string EncryptOptional() =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
            { DataSource = "s", Encrypt = Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Optional }.ConnectionString;

        public static string EncryptParsed() =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
            { DataSource = "s", Encrypt = Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Parse("Optional") }.ConnectionString;

        public static string EncryptMandatory() =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
            { DataSource = "s", Encrypt = Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory }.ConnectionString;

        public static string EncryptTrue() =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder { DataSource = "s", Encrypt = true }.ConnectionString;

        public static string EncryptVariable(bool x) =>
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder { DataSource = "s", Encrypt = x }.ConnectionString;

        // rows 14-15 (G1-03, tripwire): Encrypt switched off in a literal, or the indexer key
        public static string EncryptFalseLiteral(string server) => "Server=" + server + ";Encrypt=False;";

        public static string EncryptNoLiteral(string server) => "Server=" + server + ";Encrypt = no;";

        public static string EncryptOptionalLiteral(string server) => "Server=" + server + ";Encrypt=Optional;";

        public static string EncryptIndexer()
        {
            var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder();
            b["Encrypt"] = false;
            return b.ConnectionString;
        }
    }

    /// <summary>Callees with a parameter named <c>trustServerCertificate</c>, for the arm-1b specimens. No default
    /// values here, so arm 1c fires only on <see cref="Specimens.ParameterDefaultTrue"/>.</summary>
    internal static class TrustSink
    {
        public static void RunAsync(string s, bool trustServerCertificate) { }

        public static void Middle(string x, bool trustServerCertificate, int y) { }
    }

    internal sealed class TrustSinkFactory
    {
        public TrustSinkFactory(string cs, bool trustServerCertificate) { }
    }

    internal sealed class InitialiserSpecimen
    {
        public bool TrustServerCertificate { get; set; } = true;
    }
#pragma warning restore CS0219, IDE0059
}
