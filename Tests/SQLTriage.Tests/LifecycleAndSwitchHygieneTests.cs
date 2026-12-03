/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Services;
using SQLTriage.Pages;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lifecycle and server-switch hygiene (bundle-app-review-low-hygiene; lane antigravity-waves-1-7-land, K18 /
    /// finding W1-02): ONE TEST PER MEMBER THAT FAILS WHEN THAT MEMBER'S GUARD IS REMOVED. The first version of this
    /// class called StopAsync twice on a service that never started, which passes with no lock at all.
    ///
    /// <para>Where a guard can be driven it is driven (the ServerModeService lifecycle lock; CodeHotspots' early
    /// return). Where it cannot be driven without a renderer (there is no bUnit here), the guard is read from
    /// STRUCTURE: the syntax tree of the C# the Razor generator wrote for the page
    /// (<see cref="ProductSyntaxTrees"/>, no <c>.razor</c> text is read), so removing the generation test or the
    /// disposed test at the site turns the test red.</para>
    ///
    /// <para>Two rows are written ahead of their fix and are RED until stage A2 lands it: a confirmed grid action is
    /// not cancelled by leaving the page (W1-04, ruling R4), and CodeHotspots clears its loading flag on an early
    /// return that bumped the generation (W1-03).</para>
    /// </summary>
    public sealed class LifecycleAndSwitchHygieneTests
    {
        private readonly ITestOutputHelper _out;

        public LifecycleAndSwitchHygieneTests(ITestOutputHelper output) => _out = output;

        private const string WhatIsRead =
            "the reload methods and timer callbacks read from the Razor-generated documents (embedded in a Release build only)";

        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

        [Fact]
        public void CtsHoldingComponents_ImplementIDisposable_AndDisposeCancelsAPendingRead()
        {
            Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(Onboarding)));
            Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(DataGrid)));

            // CheckValidator is compiled out in community builds; check when present (full profile).
            var checkValidatorType = typeof(AlertBaselineService).Assembly.GetType("SQLTriage.Pages.CheckValidator");
            if (checkValidatorType != null)
                Assert.True(typeof(IDisposable).IsAssignableFrom(checkValidatorType));

            var onboarding = new Onboarding();
            var onboardingCts = new CancellationTokenSource();
            var onboardingToken = onboardingCts.Token;
            typeof(Onboarding).GetField("_cts", Private)!.SetValue(onboarding, onboardingCts);

            ((IDisposable)onboarding).Dispose();
            Assert.True(onboardingToken.IsCancellationRequested);
        }

        /// <summary>
        /// W1-04, ruling R4: a confirmed SQL write is never cancelled by leaving the page. DataGrid's per-row action
        /// tokens (<c>_actionCts</c>) belong to actions the user confirmed (DynamicDashboard ConfirmAction), so Dispose
        /// must leave them running. RED until stage A2 changes DataGrid.Dispose, which today cancels every one.
        /// </summary>
        [Fact]
        public void DataGrid_Dispose_does_not_cancel_a_confirmed_action_in_flight()
        {
            var grid = new DataGrid();
            var field = typeof(DataGrid).GetField("_actionCts", Private);
            Assert.True(field != null, "DataGrid._actionCts (the per-row action tokens) is not declared under that name any more: point this test at the confirmed-action tokens");
            var actions = (Dictionary<int, CancellationTokenSource>)field!.GetValue(grid)!;
            using var confirmedWrite = new CancellationTokenSource();
            var token = confirmedWrite.Token;
            actions[0] = confirmedWrite;

            ((IDisposable)grid).Dispose();

            Assert.False(token.IsCancellationRequested,
                "leaving the page cancelled a confirmed action part-way through (ruling R4: Dispose cancels reads only)");
        }

        // ── ServerModeService: one lifecycle at a time ───────────────────────────────────────────────────

        private static (SemaphoreSlim Gate, FieldInfo Host) Lifecycle(ServerModeService service)
        {
            var gateField = typeof(ServerModeService).GetField("_lifecycleLock", Private);
            Assert.True(gateField != null, "ServerModeService has no _lifecycleLock: StartAsync and StopAsync are not serialised");
            var hostField = typeof(ServerModeService).GetField("_webApp", Private);
            Assert.True(hostField != null, "ServerModeService._webApp (the running host) is not declared under that name any more");
            return ((SemaphoreSlim)gateField!.GetValue(service)!, hostField!);
        }

        /// <summary>
        /// Two concurrent StartAsync calls give ONE host. The first start is modelled as it really is part-way
        /// through: it holds the lifecycle lock and has built its host. The second call must wait for the lock, then
        /// see that host and start nothing. With the lock removed (or widened) the second call does not wait: it is
        /// already complete when it returns. No listener is opened by this test: the host object is never started.
        /// </summary>
        [Fact]
        public async Task ServerModeService_a_second_StartAsync_waits_for_the_first_and_starts_no_second_host()
        {
            var service = new ServerModeService(NullLogger<ServerModeService>.Instance);
            var (gate, host) = Lifecycle(service);

            Assert.True(gate.Wait(0), "the lifecycle lock starts free");
            var firstHost = RuntimeHelpers.GetUninitializedObject(host.FieldType);   // never constructed, never started
            GC.SuppressFinalize(firstHost);
            host.SetValue(service, firstHost);
            try
            {
                var second = service.StartAsync();
                Assert.False(second.IsCompleted, "a second StartAsync ran while a start was in flight: it did not wait for the lifecycle lock");

                gate.Release();
                await second.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Same(firstHost, host.GetValue(service));
                Assert.True(gate.Wait(0), "StartAsync gave the lifecycle lock back");
                gate.Release();
            }
            finally
            {
                host.SetValue(service, null);
            }

            await service.DisposeAsync();
        }

        [Fact]
        public async Task ServerModeService_StopAsync_waits_for_a_start_in_flight()
        {
            var service = new ServerModeService(NullLogger<ServerModeService>.Instance);
            var (gate, _) = Lifecycle(service);

            Assert.True(gate.Wait(0), "the lifecycle lock starts free");
            var stop = service.StopAsync();
            Assert.False(stop.IsCompleted, "StopAsync ran while a start was in flight: it did not wait for the lifecycle lock");

            gate.Release();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(service.IsRunning);

            await service.DisposeAsync();
        }

        [Fact]
        public async Task ServerModeService_ConcurrentStopCalls_WhenNotRunning_CompleteCleanly()
        {
            await using var svc = new ServerModeService(NullLogger<ServerModeService>.Instance);
            await Task.WhenAll(svc.StopAsync(), svc.StopAsync());
            Assert.False(svc.IsRunning);
        }

        // ── Server-switch guards ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// W1-03: CodeHotspots bumps its reload generation BEFORE its early returns. A load that was in flight then
        /// skips its own <c>_loading = false</c> (its generation is stale), so the early return must clear the flag
        /// or the page shows "loading" for ever. Driven through the "server not found" return, which touches no
        /// service. RED until stage A2 fixes the early returns.
        /// </summary>
        [Fact]
        public async Task CodeHotspots_an_early_return_after_the_generation_bump_clears_the_loading_flag()
        {
            var type = typeof(AlertBaselineService).Assembly.GetType("SQLTriage.Pages.CodeHotspots");
            if (type == null)
            {
                // Round A3-6 (ruling A36C-3): absent is accepted ONLY when THE ONE RULE proves the community build removes it.
                Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Pages.CodeHotspots", _out),
                    "SQLTriage.Pages.CodeHotspots is missing from the product assembly, and the community build is not what removes it");
                return;
            }

            var page = Activator.CreateInstance(type)!;
            type.GetField("_loading", Private)!.SetValue(page, true);                 // a load for the previous server is in flight
            type.GetField("_selectedServer", Private)!.SetValue(page, "a-server-that-is-not-in-the-list");
            var reload = type.GetMethod("ReloadCurrentLevelAsync", Private);
            Assert.True(reload != null, "CodeHotspots.ReloadCurrentLevelAsync is not declared under that name any more");

            await (Task)reload!.Invoke(page, null)!;

            Assert.False((bool)type.GetField("_loading", Private)!.GetValue(page)!,
                "the reload returned early after bumping the generation and left _loading true: the in-flight load's "
                + "finally now skips its reset, so the page shows the loading placeholder for ever");
        }

        private static bool IsStateWrite(SyntaxNode node)
            => node is AssignmentExpressionSyntax { Left: IdentifierNameSyntax target } && target.Identifier.ValueText.StartsWith('_')
            || node is InvocationExpressionSyntax call && CatchCensus.InvokedName(call) == "StateHasChanged";

        /// <summary>
        /// The generation guard of the two pages wave 1 fixed, read from the generated C#: in the reload method, every
        /// write to a page field and every StateHasChanged inside a catch or finally block sits under an <c>if</c> that
        /// tests <c>_reloadGen</c>. A superseded load that fails or finishes late must write nothing.
        /// </summary>
        [Theory]
        [InlineData("Pages/DiskIo.razor", "ReloadAsync")]
        [InlineData("Pages/CodeHotspots.razor", "ReloadCurrentLevelAsync")]
        public void A_superseded_reload_writes_no_state_in_its_catch_or_finally(string razorPath, string methodName)
        {
            var page = ProductSyntaxTrees.Razor(ProductSyntaxTrees.Load(_out, WhatIsRead), razorPath);
            if (page == null)
            {
                // Round A3-6 (ruling A36C-3): absent is accepted ONLY when THE ONE RULE proves the community build removes it.
                Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(razorPath, _out),
                    razorPath + " has no generated document in this build, and the community build is not what removes it");
                return;
            }

            var method = Assert.Single(page.Root.DescendantNodes().OfType<MethodDeclarationSyntax>(), m => m.Identifier.ValueText == methodName);
            var guarded = 0;
            var unguarded = new List<string>();
            foreach (var statement in method.DescendantNodes().OfType<TryStatementSyntax>())
            {
                var blocks = statement.Catches.Select(c => c.Block).ToList();
                if (statement.Finally != null) blocks.Add(statement.Finally.Block);
                foreach (var block in blocks)
                    foreach (var write in block.DescendantNodes().Where(IsStateWrite))
                    {
                        var underGenerationTest = write.Ancestors().TakeWhile(a => a != block).OfType<IfStatementSyntax>()
                            .Any(i => i.Condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "_reloadGen"));
                        if (underGenerationTest) guarded++;
                        else unguarded.Add($"{razorPath}:{page.LineOf(write)} {CatchCensus.Normalize(write.ToString())}");
                    }
            }

            Assert.True(guarded > 0, $"liveness: {razorPath} {methodName} writes no state in a catch or finally block; the test reads nothing");
            Assert.True(unguarded.Count == 0,
                "A superseded reload still writes page state (no test of _reloadGen around it): " + string.Join(" | ", unguarded));
        }

        // ── Timer guards ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A timer can fire once more after Dispose (the callback was already queued). Every <c>Elapsed</c> lambda of
        /// the three types wave 1 guarded starts with <c>if (_disposed) return;</c>. Read from structure: the lambdas
        /// are enumerated from the type's syntax tree, so a new timer in one of these types is checked too.
        /// </summary>
        [Theory]
        [InlineData("Pages/DiagnosticsRoadmap.razor", true)]
        [InlineData("Pages/VulnerabilityAssessment.razor.cs", false)]
        [InlineData("Data/Services/AlertBaselineService.cs", false)]
        public void A_timer_callback_does_nothing_after_Dispose(string path, bool razor)
        {
            var trees = ProductSyntaxTrees.Load(_out, WhatIsRead);
            var tree = razor ? ProductSyntaxTrees.Razor(trees, path) : trees.FirstOrDefault(t => !t.IsRazor && t.Path == path);
            var callbacks = tree == null
                ? new List<AnonymousFunctionExpressionSyntax>()
                : tree.Root.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                    .Where(a => a.IsKind(SyntaxKind.AddAssignmentExpression) && CatchCensus.LastIdentifier(a.Left) == "Elapsed")
                    .Select(a => a.Right).OfType<AnonymousFunctionExpressionSyntax>().ToList();
            if (callbacks.Count == 0)
            {
                // Round A3-6 (ruling A36C-3): no lambda is accepted ONLY for a page with no generated document that THE
                // ONE RULE proves the community build removes. A file that was read and holds no timer fails everywhere.
                Assert.True(tree == null && SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(path, _out),
                    path + " holds no Elapsed lambda, and it is not a page the community build removes: the timer moved, point this test at it");
                return;
            }

            var unguarded = callbacks
                .Where(c => !(c.Body is BlockSyntax { Statements.Count: > 0 } body
                              && CatchCensus.Normalize(body.Statements[0].ToString()) == "if (_disposed) return;"))
                .Select(c => $"{path}:{tree!.LineOf(c)} {CatchCensus.Normalize(c.ToString())}")
                .ToList();

            Assert.True(unguarded.Count == 0,
                "A timer callback does work after Dispose (its first statement is not `if (_disposed) return;`): " + string.Join(" | ", unguarded));
        }
    }
}
