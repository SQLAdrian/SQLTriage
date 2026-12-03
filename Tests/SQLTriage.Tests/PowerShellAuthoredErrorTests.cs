/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-AUTH for PowerShell results (lane bundle-operator-error-text M3, 2026-11-14) ─────────────────────────────────────
//
// The product's own PowerShell sentences ("PowerShell is not available on this system.", "Command was cancelled.",
// "Command timed out after N seconds.", "PowerShell exited with code N", "Failed to execute PowerShell: " + text already
// composed) reach the operator UNCHANGED, while the powershell.exe error stream (text from outside the product) stays
// composed. Until M3 they all sat in PowerShellResult.Error, and the three sinks composed Error, so the product's sentences
// became the house sentence (and P6's already-composed text was composed a second time, a second log reference).
//
// Rows (brief shape table M3 + critic C3/C5): P1 no PowerShell, P2 cancelled, P3 timed out, P4 non-zero exit with no stderr,
// P5 non-zero exit with stderr, P6 the launch threw, P7 success with stderr, P8 failure with whitespace-only stderr, P11
// success with no stderr and a ParseError. (a) The producer rows run through the REAL PowerShellService and powershell.exe
// (P1 and P6 by setting its private _resolvedPwsh); (b) ErrorForOperator over each row's result; (c) the three sinks'
// IL calls ErrorForOperator and no longer call SafeErrorText.ComposeText themselves. No sink is driven end to end (the
// host probe needs dbatools and WinRM, the remediation executor the elevation and dbatools gates): stated, not hidden.
// New members (AuthoredError, ErrorForOperator) are read by REFLECTION so this class compiles on the base, where they are
// missing (RED). P7's stderr is written with [Console]::Error.WriteLine, because Write-Warning goes to the host's warning
// stream (stdout) under -Command -, not to stderr.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    [PinsNoProductNumber("pins no number: the wiring fact reads three sink methods' IL and asserts a PRESENCE (an ErrorForOperator "
        + "call) and an EMPTINESS (no SafeErrorText.ComposeText call); the rest is behaviour through powershell.exe.")]
    public sealed class PowerShellAuthoredErrorTests
    {
        private readonly ITestOutputHelper _out;
        public PowerShellAuthoredErrorTests(ITestOutputHelper output) => _out = output;

        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static string? Authored(PowerShellResult r)
        {
            var p = typeof(PowerShellResult).GetProperty("AuthoredError");
            p.Should().NotBeNull("PowerShellResult.AuthoredError carries the product's own sentence (M3)");
            return (string?)p!.GetValue(r);
        }

        private static string? ForOperator(PowerShellResult r, ILogger? log)
        {
            var m = typeof(PowerShellResult).GetMethod("ErrorForOperator");
            m.Should().NotBeNull("PowerShellResult.ErrorForOperator is the one way a sink shows a failed run (M3)");
            return (string?)m!.Invoke(r, new object?[] { false, log, "test" });
        }

        /// <summary>The log lines a composer wrote under a reference ("Handled error" / "Handled failure").</summary>
        private static List<string> Handled(SqldbaUploadTestKit.RecordingLogger<PowerShellService> log)
            => log.Entries.Where(e => e.Message.Contains("Handled", StringComparison.Ordinal)).Select(e => e.Message).ToList();

        private static PowerShellService Service(SqldbaUploadTestKit.RecordingLogger<PowerShellService> log, bool pwsh = true, string? path = null)
        {
            var ps = new PowerShellService(log);
            if (!pwsh || path != null)
                typeof(PowerShellService).GetField("_resolvedPwsh", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ps, path);
            return ps;
        }

        [Fact]
        public async Task P1_no_PowerShell_reaches_the_operator_unchanged()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var r = await Service(log, pwsh: false).ExecuteAsTextAsync("Write-Output x");
            r.Success.Should().BeFalse();
            Authored(r).Should().Be("PowerShell is not available on this system.");
            r.Error.Should().BeNull("Error holds the error stream only");
            ForOperator(r, log).Should().Be("PowerShell is not available on this system.");
        }

        [Fact]
        public async Task P2_a_cancelled_command_reaches_the_operator_unchanged()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var ps = Service(log);
            if (!ps.IsPowerShellAvailable) throw new InvalidOperationException("this box has no powershell.exe; the producer rows need one");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            var r = await ps.ExecuteAsTextAsync("Start-Sleep -Seconds 20", timeoutSeconds: 60, cancellationToken: cts.Token);
            Authored(r).Should().Be("Command was cancelled.");
            ForOperator(r, log).Should().Be("Command was cancelled.");
        }

        [Fact]
        public async Task P3_a_timed_out_command_reaches_the_operator_unchanged()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var ps = Service(log);
            if (!ps.IsPowerShellAvailable) throw new InvalidOperationException("this box has no powershell.exe; the producer rows need one");
            var r = await ps.ExecuteAsTextAsync("Start-Sleep -Seconds 5", timeoutSeconds: 1);
            Authored(r).Should().Be("Command timed out after 1 seconds.");
            ForOperator(r, log).Should().Be("Command timed out after 1 seconds.");
        }

        [Fact]
        public async Task P4_a_non_zero_exit_with_no_stderr_reaches_the_operator_unchanged()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var ps = Service(log);
            if (!ps.IsPowerShellAvailable) throw new InvalidOperationException("this box has no powershell.exe; the producer rows need one");
            var r = await ps.ExecuteAsTextAsync("exit 3");
            Authored(r).Should().Be("PowerShell exited with code 3");
            string.IsNullOrWhiteSpace(r.Error).Should().BeTrue("the stream was empty; the exit sentence is not stream text");
            ForOperator(r, log).Should().Be("PowerShell exited with code 3");
            Handled(log).Should().BeEmpty("an authored sentence is never composed, so nothing is logged under a reference");
        }

        [Fact]
        public async Task P5_a_non_zero_exit_with_stderr_composes_the_stream_once_and_says_no_exit_sentence()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var ps = Service(log);
            if (!ps.IsPowerShellAvailable) throw new InvalidOperationException("this box has no powershell.exe; the producer rows need one");
            var r = await ps.ExecuteAsTextAsync("Write-Error 'SECRET-CANARY-stderr'; exit 1");
            r.Success.Should().BeFalse();
            r.Error.Should().Contain("SECRET-CANARY-stderr");
            Authored(r).Should().BeNull("the stream speaks for itself; the exit sentence is written only when the stream is empty");
            var shown = ForOperator(r, log);
            _out.WriteLine(shown);
            SafeErrorText.IsHouseSentence(shown!).Should().BeTrue("stream text is composed for a sink (fullText: false): " + shown);
            Handled(log).Should().ContainSingle("the stream is logged once, under the reference the house sentence names");
        }

        [Fact]
        public async Task P6_a_launch_failure_is_composed_once_and_reaches_the_operator_unchanged()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var ps = Service(log, path: @"C:\no-such-folder-oet\no-such-powershell.exe");
            var r = await ps.ExecuteAsTextAsync("Write-Output x");
            r.Success.Should().BeFalse();
            var authored = Authored(r);
            _out.WriteLine(authored);
            authored.Should().StartWith("Failed to execute PowerShell: ");
            SafeErrorText.IsComposed(authored!.Substring("Failed to execute PowerShell: ".Length)).Should().BeTrue(
                "the launch exception was composed once in the catch (ForResult): " + authored);
            Handled(log).Should().ContainSingle("the launch exception is composed once in the catch");
            ForOperator(r, log).Should().Be(authored, "already composed, so never composed again");
            Handled(log).Should().ContainSingle("one failure, one log reference (INV-RA): ErrorForOperator adds no second line");
        }

        [Fact]
        public async Task P7_success_with_stderr_and_P11_success_with_a_parse_error()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var ps = Service(log);
            if (!ps.IsPowerShellAvailable) throw new InvalidOperationException("this box has no powershell.exe; the producer rows need one");
            var r = await ps.ExecuteAsDataTableAsync("[Console]::Error.WriteLine('SECRET-CANARY-warn')");
            r.Success.Should().BeTrue();
            r.Error.Should().Contain("SECRET-CANARY-warn");
            Authored(r).Should().BeNull();
            var shown = ForOperator(r, log);
            SafeErrorText.IsHouseSentence(shown!).Should().BeTrue("P7: a host probe with no rows shows the stream composed: " + shown);

            var p11 = new PowerShellResult { Success = true, Output = "{not json", ParseError = "the parse error sentence" };
            (ForOperator(p11, log) ?? p11.ParseError).Should().Be("the parse error sentence", "P11: no stream, no authored sentence: the sink's ParseError");
        }

        [Fact]
        public void P8_whitespace_stderr_shows_the_authored_sentence_and_composes_nothing()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<PowerShellService>();
            var r = new PowerShellResult { Success = false, ExitCode = 2, Error = "  \r\n" };
            typeof(PowerShellResult).GetProperty("AuthoredError")?.SetValue(r, "PowerShell exited with code 2");
            ForOperator(r, log).Should().Be("PowerShell exited with code 2");
            Handled(log).Should().BeEmpty();
            ForOperator(new PowerShellResult { Success = false, Error = "   " }, log).Should().BeNull("no sentence and no stream: the sink's own fallback");
        }

        // ── (c) the three sinks' wiring, read from the product IL ────────────────────────────────────────────────────

        [Theory]
        [InlineData("SQLTriage.Data.Services.HostProbe.HostProbeService", "RunGatedProbeAsync")]
        [InlineData("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor", "PreviewAsync")]
        [InlineData("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor", "ExecuteViaDbatoolsAsync")]
        public void Each_sink_shows_a_failed_run_through_ErrorForOperator(string typeName, string method)
        {
            var t = typeof(SafeErrorText).Assembly.GetType(typeName);
            if (t is null && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(typeName, _out))
                return;
            t.Should().NotBeNull(typeName);
            var m = t!.GetMethods(All).Where(x => x.Name == method).ToList();
            m.Should().ContainSingle($"{typeName}.{method} is one method");
            var body = m[0].GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                .GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) ?? (MethodBase)m[0];
            var il = I1ConfigStoreAnalyzer.IlOf(body);
            il.Should().NotBeNull();
            var called = I1ConfigStoreAnalyzer.Decode(il!)
                .Where(c => c.Op == OpCodes.Call || c.Op == OpCodes.Callvirt)
                .Select(c => I1ConfigStoreAnalyzer.Resolve(body.Module, c.Token, body))
                .Where(c => c != null).Select(c => c!).ToList();
            foreach (var c in called.Where(c => c.DeclaringType == typeof(PowerShellResult) || c.DeclaringType == typeof(SafeErrorText)))
                _out.WriteLine(method + " -> " + c.DeclaringType!.Name + "." + c.Name);
            called.Should().Contain(c => c.DeclaringType == typeof(PowerShellResult) && c.Name == "ErrorForOperator",
                $"{method} shows a failed run's error through PowerShellResult.ErrorForOperator (the product's sentence unchanged, the stream composed)");
            called.Should().NotContain(c => c.DeclaringType == typeof(SafeErrorText) && c.Name == "ComposeText",
                $"{method} must not compose the error stream itself: ComposeText of the stream lives in ErrorForOperator only");
        }
    }
}
