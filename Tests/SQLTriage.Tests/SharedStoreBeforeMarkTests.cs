/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE, process-shared stores (lane bundle-operator-error-text M5, 2026-11-14) ─────────────────────────────────────
//
// Text a component writes into a PROCESS-SHARED store (QuickCheckStateService, ReportBundleService: one copy every circuit
// reads) never carries full failure text, whoever wrote it and whenever. Until M5 the toast overload of
// SafeErrorText.ForSharedStore read ToastService.SharedStoreShowsFullFailureText (the desktop circuit AND no one-way
// browser mark yet), so text a desktop circuit wrote BEFORE Server Mode forwarded the stores kept full text, and a LAN
// circuit read it afterwards. M5 deleted that overload, the property and the mark.
//
// Rows (brief shape table M5, critic C10): X1 a desktop circuit, unmarked bus, writes through every ForSharedStore overload
// the product has: the house sentence; X1b the two pages that write those stores call only an overload with no circuit
// parameter (read from the product IL); X2 the full-text flag and the mark are gone; X3 the circuit-less overload is
// unchanged (the house sentence). Every fact reads members by reflection so the class compiles on the base, where X1, X1b
// and X2 are RED. X1c and X1d (gate F2, fix round 1) run the two pages' REAL catches on a DESKTOP circuit (the caller that
// reads full text everywhere else) and read what the shared store got: QuickCheck.RunChecks' fatal catch into
// QuickCheckStateService.StatusMessage, ReportBundles.GenerateAsync's catch into ReportBundleService.RecordFailure. A page
// that goes back to a caller-dependent composer (SafeErrorText.For(ex, UserState, Logger)) stores full text, and they go RED.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    [PinsNoProductNumber("pins no number: X1b reads two pages' IL and asserts a PRESENCE (a ForSharedStore call) and an EMPTINESS "
        + "(no call of an overload with a ToastService parameter); the other rows are behaviour and reflection.")]
    public sealed class SharedStoreBeforeMarkTests : IDisposable
    {
        private const string Canary = "SECRET-CANARY-shared-store-before-mark";
        private readonly ITestOutputHelper _out;
        public SharedStoreBeforeMarkTests(ITestOutputHelper output)
        {
            _out = output;
            Directory.CreateDirectory(_dir);
        }

        private static IEnumerable<MethodInfo> Overloads()
            => typeof(SafeErrorText).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "ForSharedStore");

        [Fact]
        public void X1_a_desktop_circuit_before_the_mark_writes_the_house_sentence_through_every_overload()
        {
            var desktop = new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.Desktop);
            desktop.ShowsFullFailureText.Should().BeTrue("precondition: the circuit is the desktop window's");
            var overloads = Overloads().ToList();
            overloads.Should().NotBeEmpty("liveness: SafeErrorText.ForSharedStore exists");
            foreach (var m in overloads)
            {
                var args = m.GetParameters().Select(p =>
                    p.ParameterType == typeof(Exception) ? new IOException(Canary)
                    : p.ParameterType == typeof(ToastService) ? desktop
                    : p.HasDefaultValue ? p.DefaultValue
                    : (object?)null).ToArray();
                var text = (string)m.Invoke(null, args)!;
                _out.WriteLine(m + " -> " + text);
                text.Should().NotContain(Canary, $"{m} writes a process-shared store a LAN circuit reads later");
                text.Should().StartWith("That did not work.");
            }
        }

        [Theory]
        [InlineData("QuickCheck")]
        [InlineData("ReportBundles")]
        public void X1b_the_pages_that_write_a_shared_store_call_no_overload_that_reads_a_circuit(string page)
        {
            var types = I1ConfigStoreAnalyzer.TypesOf(typeof(SafeErrorText).Assembly)
                .Where(t => t != null && t.Name == page && t.DeclaringType == null
                            && typeof(Microsoft.AspNetCore.Components.ComponentBase).IsAssignableFrom(t))
                .ToList();
            if (types.Count == 0 && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(page, _out))
                return;
            types.Should().ContainSingle($"the page {page} must exist exactly once");

            var calls = new List<MethodBase>();
            foreach (var t in ExceptionTextIl.WithNested(types[0]))
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il is null) continue;
                    foreach (var c in I1ConfigStoreAnalyzer.Decode(il).Where(c => c.Op == OpCodes.Call || c.Op == OpCodes.Callvirt))
                        if (I1ConfigStoreAnalyzer.Resolve(m.Module, c.Token, m) is { } called
                            && called.DeclaringType == typeof(SafeErrorText) && called.Name == "ForSharedStore")
                            calls.Add(called);
                }
            foreach (var c in calls) _out.WriteLine(page + " -> " + c);
            calls.Should().NotBeEmpty($"liveness: {page} writes its shared store through SafeErrorText.ForSharedStore");
            calls.Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(ToastService))).Should().BeEmpty(
                $"{page} writes a process-shared store; an overload that takes the circuit's ToastService reads its full-text flag");
        }

        [Fact]
        public void X2_the_full_text_flag_for_shared_stores_and_the_browser_mark_are_gone()
        {
            typeof(ToastService).GetProperty("SharedStoreShowsFullFailureText").Should().BeNull(
                "a process-shared store never reads a circuit's full-text flag");
            typeof(ToastBroadcast).GetProperty("ReachesBrowserCircuits").Should().BeNull("a guard with no reader pins nothing (C11)");
            typeof(ToastBroadcast).GetMethod("MarkReachesBrowserCircuits").Should().BeNull("a guard with no reader pins nothing (C11)");
        }

        [Fact]
        public void X3_the_circuit_less_overload_writes_the_house_sentence()
        {
            var text = SafeErrorText.ForSharedStore(new IOException(Canary), (ILogger?)null);
            text.Should().NotContain(Canary);
            SafeErrorText.IsHouseSentence(text).Should().BeTrue(text);
        }

        [Fact]
        public async Task X1c_QuickCheck_fatal_catch_on_a_desktop_circuit_stores_the_house_sentence()
        {
            using var state = new QuickCheckStateService();
            var executor = (CheckExecutionService)RuntimeHelpers.GetUninitializedObject(typeof(CheckExecutionService));
            foreach (var name in new[] { "_resultsByInstance", "_lastSummary", "_lastRunResults" })
            {
                var f = typeof(CheckExecutionService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException($"CheckExecutionService.{name} not found");
                f.SetValue(executor, Activator.CreateInstance(f.FieldType));
            }
            ComponentProbe.SetField(executor, "_logger", NullLogger<CheckExecutionService>.Instance);

            var page = new SQLTriage.Pages.QuickCheck();
            ComponentProbe.Inject(page, "UserState", SafeErrorTextTests.State(HostEnvironmentInfo.Desktop, _dir));
            ComponentProbe.Inject(page, "Toast", new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.Desktop));
            ComponentProbe.Inject(page, "State", state);
            ComponentProbe.Inject(page, "CheckExecutor", executor);
            ComponentProbe.Inject(page, "Logger", new ListLogger<SQLTriage.Pages.QuickCheck>());
            // View is left null: RunChecks' first read inside its try throws, so its fatal catch writes the store.
            await ComponentProbe.Call(page, "RunChecks");

            _out.WriteLine("StatusMessage -> " + state.StatusMessage);
            const string head = "Error running checks: ";
            state.StatusMessage.Should().StartWith(head, "liveness: the fatal catch wrote the shared store");
            var stored = state.StatusMessage.Substring(head.Length);
            SafeErrorText.IsHouseSentence(stored).Should().BeTrue(
                $"QuickCheckStateService is one copy every circuit reads; a desktop circuit wrote '{stored}'");
        }

        [Fact]
        public async Task X1d_ReportBundles_catch_on_a_desktop_circuit_hands_RecordFailure_the_house_sentence()
        {
            var svc = (ReportBundleService)RuntimeHelpers.GetUninitializedObject(typeof(ReportBundleService));
            var svcLog = new ListLogger<ReportBundleService>();
            ComponentProbe.SetField(svc, "_logger", svcLog);

            var page = new SQLTriage.Pages.ReportBundles();
            ComponentProbe.Inject(page, "UserState", SafeErrorTextTests.State(HostEnvironmentInfo.Desktop, _dir));
            ComponentProbe.Inject(page, "Toast", new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.Desktop));
            ComponentProbe.Inject(page, "ReportBundleSvc", svc);
            ComponentProbe.Inject(page, "Logger", new ListLogger<SQLTriage.Pages.ReportBundles>());
            ComponentProbe.SetField(page, "_selectedServer", "srv-x1d");
            // An unattached component's StateHasChanged throws; one marked as already queued skips the render.
            (typeof(Microsoft.AspNetCore.Components.ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("ComponentBase._hasPendingQueuedRender not found")).SetValue(page, true);
            // The uninitialised service throws inside the try, so the catch hands RecordFailure its text.
            await ComponentProbe.Call(page, "GenerateAsync", "ExecutiveSummary");

            const string head = "Report bundle 'ExecutiveSummary' failed for 'srv-x1d': ";
            var recorded = svcLog.Messages.Where(m => m.StartsWith(head, StringComparison.Ordinal)).ToList();
            foreach (var m in recorded) _out.WriteLine("RecordFailure -> " + m);
            recorded.Should().ContainSingle("liveness: the catch called ReportBundleService.RecordFailure once");
            var handed = recorded[0].Substring(head.Length);
            SafeErrorText.IsHouseSentence(handed).Should().BeTrue(
                $"ReportBundleService is a singleton every circuit reads; a desktop circuit handed it '{handed}'");
        }

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "_sqlt_ssbm_" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private sealed class ListLogger<T> : ILogger<T>
        {
            private readonly ConcurrentQueue<string> _messages = new();
            public IEnumerable<string> Messages => _messages;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => _messages.Enqueue(formatter(state, exception));
        }
    }
}
