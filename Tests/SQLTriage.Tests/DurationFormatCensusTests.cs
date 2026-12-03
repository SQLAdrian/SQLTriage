/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using FluentAssertions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Census guarding INV-1 (lane durations-that-truncate): no displayed duration uses a custom TimeSpan format
    /// string whose largest field is smaller than the span can be (hh drops days, mm drops hours, ss drops minutes).
    ///
    /// <para><b>Liveness note:</b> After the fix, the product count of TimeSpan format calls is 0, so the census's
    /// liveness rests on the test-local control methods in this class and on mutation testing.</para>
    ///
    /// <para><b>What it reads:</b> IL structure of the compiled product assembly (call/callvirt to
    /// <c>TimeSpan.ToString(string)</c>, <c>TimeSpan.ToString(string, IFormatProvider)</c>, and
    /// <c>DefaultInterpolatedStringHandler.AppendFormatted&lt;TimeSpan&gt;</c> overloads taking a format string,
    /// locating the format argument by its parameter position).</para>
    ///
    /// <para><b>What it cannot see:</b>
    /// 1. A format string constructed at runtime (flagged fail-safe as "format not a literal" when passed directly,
    ///    but its runtime characters are not inspected).
    /// 2. A format passed through a helper method.
    /// 3. Composite formatting via string.Format("{0:hh\\:mm}", ts) where the format string is in a composite hole.
    /// 4. Durations broken into separate numbers (e.g. TotalHours and Minutes displayed as separate numbers).
    /// 5. Total seconds formatted as a number without unit fields.
    /// 6. Whether all displayed durations go through UptimeFormat.Format (this census enforces the absence of
    ///    truncating formats; specific page tests verify the migration of key display sites).</para>
    /// </summary>
    public class DurationFormatCensusTests
    {
        private readonly ITestOutputHelper _out;
        public DurationFormatCensusTests(ITestOutputHelper output) => _out = output;

        public record FormatHit(string MethodOwner, string MethodName, string? FormatString, bool IsTruncating, string Reason);

        [Fact]
        public void Documented_behavior_outputs_of_UptimeFormat_are_correct()
        {
            UptimeFormat.Format(TimeSpan.FromSeconds(45)).Should().Be("45 s");
            UptimeFormat.Format(TimeSpan.FromSeconds(303)).Should().Be("5 m 03 s");
            UptimeFormat.Format(TimeSpan.FromSeconds(3723)).Should().Be("1 h 02 m 03 s");
            UptimeFormat.Format(TimeSpan.FromSeconds(93907)).Should().Be("1 d 02 h 05 m 07 s");
        }

        [Fact]
        public void Old_format_strings_truncate_and_drop_highest_units()
        {
            // Documentation tests: proves why the old formats were defects
            TimeSpan.FromSeconds(93907).ToString(@"hh\:mm\:ss").Should().Be("02:05:07", "26-hour job was displayed as 2 hours");
            TimeSpan.FromSeconds(3723).ToString(@"mm\:ss").Should().Be("02:03", "1-hour run was displayed as 2 minutes");
        }

        [Fact]
        public void No_product_method_uses_a_truncating_TimeSpan_format()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                ProductIl.Product, _out, "census of TimeSpan formatting calls in product IL (Release build required)");

            var hits = ScanAssembly(ProductIl.Product);

            _out.WriteLine($"CENSUS: Total TimeSpan format calls inspected: {hits.Count}");
            foreach (var hit in hits)
            {
                _out.WriteLine($"  {hit.MethodOwner}.{hit.MethodName} format=\"{hit.FormatString}\" (truncating={hit.IsTruncating})");
            }

            var offenders = hits.Where(h => h.IsTruncating).ToList();
            if (offenders.Count > 0)
            {
                foreach (var o in offenders)
                {
                    _out.WriteLine($"OFFENDER: {o.MethodOwner}.{o.MethodName} format=\"{o.FormatString ?? "<non-literal>"}\" -> {o.Reason}");
                }
            }

            offenders.Should().BeEmpty("no product method should format a TimeSpan with a format that truncates units or is not a literal");
        }

        [Fact]
        public void Scanner_control_flags_truncating_format_in_test_assembly()
        {
            // 1. 1-argument ToString(string) with truncating literal -> flagged
            var m1 = typeof(DurationFormatCensusTests).GetMethod(
                nameof(ControlMethodWithTruncatingFormat), BindingFlags.NonPublic | BindingFlags.Static)!;
            var hits1 = ScanMethod(m1).ToList();
            hits1.Should().ContainSingle(h => h.IsTruncating, "scanner must detect the 1-arg truncating format in the control method");
            hits1[0].FormatString.Should().Be(@"hh\:mm\:ss");
            hits1[0].Reason.Should().Contain("'h'");

            // 2. 2-argument ToString(string, IFormatProvider) with truncating literal -> flagged with the literal read
            var m2 = typeof(DurationFormatCensusTests).GetMethod(
                nameof(ControlMethodWithProviderAndTruncatingFormat), BindingFlags.NonPublic | BindingFlags.Static)!;
            var hits2 = ScanMethod(m2).ToList();
            hits2.Should().ContainSingle(h => h.IsTruncating, "scanner must detect the 2-arg provider overload truncating format");
            hits2[0].FormatString.Should().Be(@"mm\:ss", "scanner must skip the provider load and read the format literal by position");
            hits2[0].Reason.Should().Contain("'m'");

            // 3. Non-literal format (read from a parameter) -> flagged fail-safe as "format not a literal"
            var m3 = typeof(DurationFormatCensusTests).GetMethod(
                nameof(ControlMethodWithNonLiteralFormat), BindingFlags.NonPublic | BindingFlags.Static)!;
            var hits3 = ScanMethod(m3).ToList();
            hits3.Should().ContainSingle(h => h.IsTruncating, "scanner must fail safe when the format argument is not a literal");
            hits3[0].FormatString.Should().BeNull();
            hits3[0].Reason.Should().Be("format not a literal");

            // 4. Standard format ToString("c") -> NOT flagged
            var m4 = typeof(DurationFormatCensusTests).GetMethod(
                nameof(ControlMethodWithStandardFormat), BindingFlags.NonPublic | BindingFlags.Static)!;
            var hits4 = ScanMethod(m4).ToList();
            hits4.Should().ContainSingle();
            hits4[0].FormatString.Should().Be("c");
            hits4[0].IsTruncating.Should().BeFalse("standard format 'c' does not truncate units");
        }

        [Fact]
        public void Pages_call_UptimeFormat()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                ProductIl.Product, _out, "verification of UptimeFormat calls in razor components");

            // 1. FullAudit.razor
            var fullAuditType = ProductIl.Product.GetType("SQLTriage.Pages.FullAudit");
            fullAuditType.Should().NotBeNull("SQLTriage.Pages.FullAudit must exist in the product assembly");
            CallsUptimeFormat(fullAuditType!).Should().BeTrue("FullAudit component should call UptimeFormat.Format for its elapsed display");

            // 2. AgentJobTimeline.razor (absent in community when operations module is off)
            var agentJobTimelineType = ProductIl.Product.GetType("SQLTriage.Pages.AgentJobTimeline");
            if (agentJobTimelineType is null)
            {
                _out.WriteLine("SKIPPED: SQLTriage.Pages.AgentJobTimeline is absent in this build profile (operations module off).");
            }
            else
            {
                CallsUptimeFormat(agentJobTimelineType).Should().BeTrue("AgentJobTimeline component should call UptimeFormat.Format for its duration tooltip");
            }
        }

        // Test-local control methods for scanner verification
        private static string ControlMethodWithTruncatingFormat() =>
            TimeSpan.FromSeconds(93907).ToString(@"hh\:mm\:ss");

        private static string ControlMethodWithProviderAndTruncatingFormat() =>
            TimeSpan.FromSeconds(3723).ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);

        private static string ControlMethodWithNonLiteralFormat(string fmt) =>
            TimeSpan.FromSeconds(45).ToString(fmt);

        private static string ControlMethodWithStandardFormat() =>
            TimeSpan.FromSeconds(45).ToString("c");

        public static List<FormatHit> ScanAssembly(Assembly asm)
        {
            var hits = new List<FormatHit>();
            foreach (var t in ProductIl.Types(asm))
            {
                foreach (var m in ProductIl.Methods(t))
                {
                    hits.AddRange(ScanMethod(m));
                }
            }
            return hits;
        }

        private static bool IsProviderLoadInstruction(SessionSafetyAnalyzer.Instr ins, MethodBase enclosingMethod)
        {
            var op = ins.Op;
            if (op == OpCodes.Ldnull ||
                op == OpCodes.Ldloc || op == OpCodes.Ldloc_S ||
                op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3 ||
                op == OpCodes.Ldarg || op == OpCodes.Ldarg_S ||
                op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3 ||
                op == OpCodes.Ldsfld)
            {
                return true;
            }

            if ((op == OpCodes.Call || op == OpCodes.Callvirt) && ins.Op.OperandType == OperandType.InlineMethod)
            {
                try
                {
                    var getter = SessionSafetyAnalyzer.Resolve(enclosingMethod.Module, ins.Token, enclosingMethod);
                    if (getter is not null && getter.IsStatic && getter.GetParameters().Length == 0)
                    {
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        public static IEnumerable<FormatHit> ScanMethod(MethodBase m)
        {
            byte[]? il = null;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
            if (il is not { Length: > 0 }) yield break;

            List<SessionSafetyAnalyzer.Instr> instrs;
            try { instrs = SessionSafetyAnalyzer.Decode(il); } catch { yield break; }

            for (int i = 0; i < instrs.Count; i++)
            {
                var ins = instrs[i];
                if (ins.Op.OperandType != OperandType.InlineMethod) continue;

                MethodBase? callee = null;
                try { callee = SessionSafetyAnalyzer.Resolve(m.Module, ins.Token, m); } catch { }
                if (callee is null) continue;

                var parameters = callee.GetParameters();

                bool isTimeSpanToString = callee.DeclaringType == typeof(TimeSpan) &&
                    callee.Name == nameof(TimeSpan.ToString) &&
                    parameters.Length >= 1 &&
                    parameters[0].ParameterType == typeof(string);

                bool isInterpolatedTimeSpan = callee.DeclaringType?.FullName == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler" &&
                    callee.Name == "AppendFormatted" &&
                    callee.IsGenericMethod &&
                    callee.GetGenericArguments().Length == 1 &&
                    callee.GetGenericArguments()[0] == typeof(TimeSpan) &&
                    parameters.Any(p => p.ParameterType == typeof(string));

                if (isTimeSpanToString || isInterpolatedTimeSpan)
                {
                    // Locate the format string argument by parameter position relative to the end of the call's parameter list.
                    // For TimeSpan.ToString(string) and AppendFormatted<TimeSpan>(..., string): format is the last parameter (trailingArgs = 0).
                    // For TimeSpan.ToString(string, IFormatProvider): provider is the last parameter, format is right before it (trailingArgs = 1).
                    int formatParamIdx = Array.FindIndex(parameters, p => p.ParameterType == typeof(string));
                    int trailingArgs = parameters.Length - 1 - formatParamIdx;

                    string? formatStr = null;
                    int j = i - 1;

                    while (j >= 0 && instrs[j].Op == OpCodes.Nop) j--;

                    if (trailingArgs == 1 && j >= 0)
                    {
                        // Skip the instruction that loads the IFormatProvider argument
                        if (IsProviderLoadInstruction(instrs[j], m))
                        {
                            j--;
                            while (j >= 0 && instrs[j].Op == OpCodes.Nop) j--;
                        }
                        else
                        {
                            j = -1; // Complex provider expression: cannot resolve literal safely -> fail safe
                        }
                    }

                    if (j >= 0 && instrs[j].Op == OpCodes.Ldstr)
                    {
                        try { formatStr = m.Module.ResolveString(instrs[j].Token); } catch { }
                    }

                    bool truncating = IsTruncatingTimeSpanFormat(formatStr, out var reason);
                    var owner = ProductIl.OwnerOf(m);
                    yield return new FormatHit(owner.Key, m.Name, formatStr, truncating, reason);
                }
            }
        }

        public static bool IsTruncatingTimeSpanFormat(string? format, out string reason)
        {
            reason = "";
            // Fail SAFE (D1): a TimeSpan format call whose format cannot be resolved to a literal is an OFFENDER
            if (format is null)
            {
                reason = "format not a literal";
                return true;
            }
            if (format.Length == 0) return false;
            // Standard TimeSpan format specifiers in .NET: c, g, G, t, T
            if (format is "c" or "g" or "G" or "t" or "T") return false;

            var sb = new StringBuilder();
            for (int i = 0; i < format.Length; i++)
            {
                if (format[i] == '\\' && i + 1 < format.Length)
                {
                    i++; // skip escaped literal
                    continue;
                }
                if (format[i] == '\'' || format[i] == '"')
                {
                    char quote = format[i++];
                    while (i < format.Length && format[i] != quote) i++;
                    continue;
                }
                sb.Append(format[i]);
            }

            string unescaped = sb.ToString();
            bool hasD = unescaped.Contains('d');
            bool hasH = unescaped.IndexOfAny(new[] { 'h', 'H' }) >= 0;
            bool hasM = unescaped.Contains('m');
            bool hasS = unescaped.Contains('s');

            if (!hasD && hasH)
            {
                reason = $"Largest unit is hours ('h'), dropping days: \"{format}\"";
                return true;
            }
            if (!hasD && !hasH && hasM)
            {
                reason = $"Largest unit is minutes ('m'), dropping hours and days: \"{format}\"";
                return true;
            }
            if (!hasD && !hasH && !hasM && hasS)
            {
                reason = $"Largest unit is seconds ('s'), dropping minutes, hours, and days: \"{format}\"";
                return true;
            }

            return false;
        }

        private static bool CallsUptimeFormat(Type t)
        {
            var allMethods = ProductIl.Methods(t)
                .Concat(t.GetNestedTypes(ProductIl.All).SelectMany(ProductIl.Methods));

            foreach (var m in allMethods)
            {
                foreach (var callee in ProductIl.Callees(m))
                {
                    if (callee.DeclaringType == typeof(UptimeFormat) && callee.Name == nameof(UptimeFormat.Format))
                        return true;
                }
            }
            return false;
        }
    }
}
