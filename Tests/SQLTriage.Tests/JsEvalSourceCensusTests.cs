/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-3 (lane benchmark-csv-drops-backslash): structure census over the compiled product assembly (Release-frozen)
/// that verifies no page or service builds JavaScript source from non-constant text and passes it to eval.
/// <para>
/// <b>What it reads:</b> the intermediate language (IL) instructions of every compiled method in the product assembly,
/// finding calls to <see cref="JSRuntimeExtensions.InvokeVoidAsync"/>, <see cref="JSRuntimeExtensions.InvokeAsync{TValue}(IJSRuntime, string, object?[])"/>,
/// and <see cref="IJSRuntime.InvokeAsync{TValue}(string, object?[])"/> whose identifier is the literal <c>"eval"</c>.
/// It verifies that the script argument is one constant string (<see cref="OpCodes.Ldstr"/> directly feeding the argument
/// array element) rather than non-constant text (string concatenation, interpolation handler, local variable, or parameter).
/// </para>
/// <para>
/// <b>What it cannot see:</b>
/// <list type="bullet">
///   <item><description>A script built in another method and passed in a variable is reported as non-constant (the safe side).</description></item>
///   <item><description>JavaScript source built entirely inside a standalone <c>.js</c> file.</description></item>
///   <item><description><see cref="IJSObjectReference"/> invocations.</description></item>
///   <item><description>Any <c>eval</c> call wrapped in a custom indirection helper method not in JSRuntimeExtensions/IJSRuntime.</description></item>
/// </list>
/// Note: INV-1's "goes through downloadFile" rule is enforced at the calling sites and verified by behaviour tests;
/// it is not enforced by this census.
/// </para>
/// </summary>
public sealed class JsEvalSourceCensusTests
{
    private readonly ITestOutputHelper _out;

    public JsEvalSourceCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// Explicit exemptions for existing non-constant eval calls in the product assembly.
    /// Maps "&lt;TypeFullName&gt;.&lt;MethodName&gt;" to a one-line reason.
    /// The census fails on any dead exemption that does not match an actual non-constant eval call.
    /// </summary>
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Pages.VulnerabilityAssessment.VaPrintToPdfAsync"] =
            "owned by lane va-print-footer-nowrap (unlanded on 2026-10-16); remove this entry when that lane converts it",
        ["SQLTriage.Components.Shared.QueryPlanModal.ToggleSummary"] =
            "script is one of two constants"
    };

    public sealed record EvalCallSite(
        string OwnerKey,
        MethodBase Method,
        bool IsConstant,
        string ScriptOrReason);

    /// <summary>
    /// Control method 1: calls eval with concatenated script. Must be flagged as non-constant.
    /// </summary>
    internal static void ControlConcatScript(IJSRuntime js, string userText)
    {
        _ = js.InvokeVoidAsync("eval", "var x = '" + userText + "';");
    }

    /// <summary>
    /// Control method 2: calls eval with a single constant string literal. Must NOT be flagged.
    /// </summary>
    internal static void ControlConstantScript(IJSRuntime js)
    {
        _ = js.InvokeVoidAsync("eval", "console.log('constant');");
    }

    /// <summary>
    /// Scans a method body's IL for calls to InvokeVoidAsync/InvokeAsync with identifier "eval".
    /// Determines whether the script argument is one constant string directly feeding the args array.
    /// </summary>
    public static List<EvalCallSite> ScanMethod(MethodBase m)
    {
        var results = new List<EvalCallSite>();
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is null || il.Length == 0) return results;

        List<SessionSafetyAnalyzer.Instr> instrs;
        try { instrs = SessionSafetyAnalyzer.Decode(il); } catch { return results; }

        var stack = new Stack<SessionSafetyAnalyzer.Instr>();
        var arrayStores = new Dictionary<SessionSafetyAnalyzer.Instr, Dictionary<int, SessionSafetyAnalyzer.Instr>>();
        var locals = new Dictionary<int, SessionSafetyAnalyzer.Instr>();

        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            var op = ins.Op;

            if (op == OpCodes.Ldstr ||
                op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S ||
                op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1 || op == OpCodes.Ldc_I4_2 ||
                op == OpCodes.Ldc_I4_3 || op == OpCodes.Ldc_I4_4 || op == OpCodes.Ldc_I4_5 ||
                op == OpCodes.Ldc_I4_6 || op == OpCodes.Ldc_I4_7 || op == OpCodes.Ldc_I4_8 ||
                op == OpCodes.Ldc_I4_M1 || op == OpCodes.Ldc_I8 || op == OpCodes.Ldc_R4 || op == OpCodes.Ldc_R8 ||
                op == OpCodes.Ldarg || op == OpCodes.Ldarg_S || op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 ||
                op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3 ||
                op == OpCodes.Ldloca || op == OpCodes.Ldloca_S ||
                op == OpCodes.Ldflda || op == OpCodes.Ldsflda || op == OpCodes.Ldnull)
            {
                stack.Push(ins);
            }
            else if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0 ||
                     op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3)
            {
                int loc = op == OpCodes.Ldloc_0 ? 0 :
                          op == OpCodes.Ldloc_1 ? 1 :
                          op == OpCodes.Ldloc_2 ? 2 :
                          op == OpCodes.Ldloc_3 ? 3 : ins.Operand;
                stack.Push(locals.TryGetValue(loc, out var val) ? val : ins);
            }
            else if (op == OpCodes.Stloc || op == OpCodes.Stloc_S || op == OpCodes.Stloc_0 ||
                     op == OpCodes.Stloc_1 || op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3)
            {
                int loc = op == OpCodes.Stloc_0 ? 0 :
                          op == OpCodes.Stloc_1 ? 1 :
                          op == OpCodes.Stloc_2 ? 2 :
                          op == OpCodes.Stloc_3 ? 3 : ins.Operand;
                var val = stack.Count > 0 ? stack.Pop() : ins;
                locals[loc] = val;
            }
            else if (op == OpCodes.Starg || op == OpCodes.Starg_S || op == OpCodes.Stsfld)
            {
                if (stack.Count > 0) stack.Pop();
            }
            else if (op == OpCodes.Brtrue || op == OpCodes.Brtrue_S || op == OpCodes.Brfalse || op == OpCodes.Brfalse_S)
            {
                if (stack.Count > 0) stack.Pop();
            }
            else if (op == OpCodes.Beq || op == OpCodes.Beq_S || op == OpCodes.Bne_Un || op == OpCodes.Bne_Un_S ||
                     op == OpCodes.Bge || op == OpCodes.Bge_S || op == OpCodes.Bgt || op == OpCodes.Bgt_S ||
                     op == OpCodes.Ble || op == OpCodes.Ble_S || op == OpCodes.Blt || op == OpCodes.Blt_S ||
                     op == OpCodes.Bge_Un || op == OpCodes.Bge_Un_S || op == OpCodes.Bgt_Un || op == OpCodes.Bgt_Un_S ||
                     op == OpCodes.Ble_Un || op == OpCodes.Ble_Un_S || op == OpCodes.Blt_Un || op == OpCodes.Blt_Un_S)
            {
                if (stack.Count > 0) stack.Pop();
                if (stack.Count > 0) stack.Pop();
            }
            else if (op == OpCodes.Ldfld)
            {
                if (stack.Count > 0) stack.Pop();
                stack.Push(ins);
            }
            else if (op == OpCodes.Ldsfld)
            {
                stack.Push(ins);
            }
            else if (op == OpCodes.Dup)
            {
                if (stack.Count > 0) stack.Push(stack.Peek());
                else stack.Push(ins);
            }
            else if (op == OpCodes.Pop)
            {
                if (stack.Count > 0) stack.Pop();
            }
            else if (op == OpCodes.Stfld)
            {
                if (stack.Count > 0) stack.Pop();
                if (stack.Count > 0) stack.Pop();
            }
            else if (op == OpCodes.Newarr)
            {
                if (stack.Count > 0) stack.Pop();
                stack.Push(ins);
                arrayStores[ins] = new Dictionary<int, SessionSafetyAnalyzer.Instr>();
            }
            else if (op == OpCodes.Stelem_Ref || op == OpCodes.Stelem || op == OpCodes.Stelem_I4 || op == OpCodes.Stelem_I)
            {
                var val = stack.Count > 0 ? stack.Pop() : ins;
                var idx = stack.Count > 0 ? stack.Pop() : ins;
                var arr = stack.Count > 0 ? stack.Pop() : ins;

                int indexVal = -1;
                if (idx.Op == OpCodes.Ldc_I4_0) indexVal = 0;
                else if (idx.Op == OpCodes.Ldc_I4_1) indexVal = 1;
                else if (idx.Op == OpCodes.Ldc_I4_2) indexVal = 2;
                else if (idx.Op == OpCodes.Ldc_I4_S || idx.Op == OpCodes.Ldc_I4) indexVal = idx.Operand;

                if (arrayStores.TryGetValue(arr, out var dict))
                {
                    dict[indexVal] = val;
                }
            }
            else if (op == OpCodes.Box || op == OpCodes.Castclass || op == OpCodes.Isinst ||
                     op == OpCodes.Conv_I1 || op == OpCodes.Conv_I2 || op == OpCodes.Conv_I4 ||
                     op == OpCodes.Conv_I8 || op == OpCodes.Conv_R4 || op == OpCodes.Conv_R8 ||
                     op == OpCodes.Conv_U1 || op == OpCodes.Conv_U2 || op == OpCodes.Conv_U4 ||
                     op == OpCodes.Conv_U8 || op == OpCodes.Conv_I || op == OpCodes.Conv_U)
            {
                if (stack.Count > 0) stack.Pop();
                stack.Push(ins);
            }
            else if (op == OpCodes.Add || op == OpCodes.Sub || op == OpCodes.Mul || op == OpCodes.Div ||
                     op == OpCodes.Ceq || op == OpCodes.Cgt || op == OpCodes.Clt)
            {
                if (stack.Count > 0) stack.Pop();
                if (stack.Count > 0) stack.Pop();
                stack.Push(ins);
            }
            else if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                var callee = SessionSafetyAnalyzer.Resolve(m.Module, ins.Token, m);
                if (callee is not null)
                {
                    bool isJsInvoke = (callee.Name is "InvokeVoidAsync" or "InvokeAsync") &&
                                      (callee.DeclaringType?.FullName is "Microsoft.JSInterop.JSRuntimeExtensions" or "Microsoft.JSInterop.IJSRuntime" ||
                                       typeof(IJSRuntime).IsAssignableFrom(callee.DeclaringType));

                    int pCount = callee.GetParameters().Length;
                    if (!callee.IsStatic && op != OpCodes.Newobj) pCount++;

                    var poppedArgs = new List<SessionSafetyAnalyzer.Instr>();
                    for (int k = 0; k < pCount && stack.Count > 0; k++)
                    {
                        poppedArgs.Add(stack.Pop());
                    }
                    poppedArgs.Reverse();

                    if (isJsInvoke && poppedArgs.Count >= 2)
                    {
                        // Parameter 1 (index 1) is the identifier string; fallback to any ldstr if popped stack has extra items
                        var identIns = (poppedArgs.Count >= 2 && poppedArgs[1].Op == OpCodes.Ldstr)
                            ? poppedArgs[1]
                            : poppedArgs.FirstOrDefault(a => a.Op == OpCodes.Ldstr);

                        if (identIns is not null)
                        {
                            string? ident = null;
                            if (identIns.Op == OpCodes.Ldstr)
                            {
                                try { ident = m.Module.ResolveString(identIns.Token); } catch { }
                            }

                            if (string.Equals(ident, "eval", StringComparison.Ordinal))
                            {
                                var owner = ProductIl.OwnerOf(m);
                                string ownerKey = $"{owner.Type.FullName}.{owner.Name}";

                                var argsIns = poppedArgs[poppedArgs.Count - 1];
                                bool isConstant = false;
                                string reason;

                                if (arrayStores.TryGetValue(argsIns, out var dict) && dict.TryGetValue(0, out var scriptValIns))
                                {
                                    if (scriptValIns.Op == OpCodes.Ldstr)
                                    {
                                        isConstant = true;
                                        string s = "";
                                        try { s = m.Module.ResolveString(scriptValIns.Token); } catch { }
                                        reason = $"Constant literal: \"{s}\"";
                                    }
                                    else
                                    {
                                        isConstant = false;
                                        reason = $"Non-constant script: argument 0 loaded by opcode {scriptValIns.Op.Name}";
                                    }
                                }
                                else
                                {
                                    isConstant = false;
                                    reason = $"Non-constant script: argument array not locally initialized with ldstr (opcode {argsIns.Op.Name})";
                                }

                                results.Add(new EvalCallSite(ownerKey, m, isConstant, reason));
                            }
                        }
                    }

                    if (callee is MethodInfo mi && mi.ReturnType != typeof(void))
                    {
                        stack.Push(ins);
                    }
                    else if (op == OpCodes.Newobj)
                    {
                        stack.Push(ins);
                    }
                }
            }
        }

        return results;
    }

    [Fact]
    public void Control_methods_in_test_assembly_flag_concatenation_and_allow_constant()
    {
        var concatMethod = typeof(JsEvalSourceCensusTests).GetMethod(nameof(ControlConcatScript), BindingFlags.NonPublic | BindingFlags.Static)!;
        var constantMethod = typeof(JsEvalSourceCensusTests).GetMethod(nameof(ControlConstantScript), BindingFlags.NonPublic | BindingFlags.Static)!;

        var concatResults = ScanMethod(concatMethod);
        Assert.Single(concatResults);
        Assert.False(concatResults[0].IsConstant, "Concatenated script in control method must be detected as non-constant");

        var constantResults = ScanMethod(constantMethod);
        Assert.Single(constantResults);
        Assert.True(constantResults[0].IsConstant, "Constant script literal in control method must be detected as constant");
    }

    [Fact]
    public void Every_eval_call_in_product_assembly_is_constant_or_exempt()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "eval call site census across the product assembly (Release)");

        var allSites = new List<EvalCallSite>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
        {
            foreach (var m in ProductIl.Methods(t))
            {
                allSites.AddRange(ScanMethod(m));
            }
        }

        Assert.True(allSites.Count >= 10, $"Liveness floor: expected at least 10 eval calls in product, saw {allSites.Count}");

        var offenders = new List<string>();
        foreach (var site in allSites)
        {
            if (!site.IsConstant)
            {
                if (!Exempt.ContainsKey(site.OwnerKey))
                {
                    offenders.Add($"{site.OwnerKey} ({site.Method.Name}): {site.ScriptOrReason}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            $"Found {offenders.Count} non-constant eval call(s) outside declared Exemptions:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Exemptions_in_census_are_not_dead()
    {
        var nonConstantOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in ProductIl.Types(ProductIl.Product))
        {
            foreach (var m in ProductIl.Methods(t))
            {
                foreach (var site in ScanMethod(m))
                {
                    if (!site.IsConstant)
                    {
                        nonConstantOwners.Add(site.OwnerKey);
                    }
                }
            }
        }

        foreach (var (exemptKey, reason) in Exempt)
        {
            Assert.True(nonConstantOwners.Contains(exemptKey),
                $"Dead exemption in JsEvalSourceCensusTests: '{exemptKey}' ({reason}) had no matching non-constant eval call in the product.");
        }
    }

    [Fact]
    public void Print_every_eval_call_site_found()
    {
        var allSites = new List<EvalCallSite>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
        {
            foreach (var m in ProductIl.Methods(t))
            {
                allSites.AddRange(ScanMethod(m));
            }
        }

        _out.WriteLine($"Total eval call sites found: {allSites.Count}");
        foreach (var site in allSites.OrderBy(s => s.OwnerKey))
        {
            string status = site.IsConstant ? "CONSTANT" : (Exempt.ContainsKey(site.OwnerKey) ? "EXEMPT" : "OFFENDER");
            _out.WriteLine($"[{status}] {site.OwnerKey} (method {site.Method.Name}) -> {site.ScriptOrReason}");
        }
    }
}
