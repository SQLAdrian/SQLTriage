/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (K7b, lane antigravity-waves-1-7-land; INV-H2 seen from the CALLER's side): a history read that
    /// failed is never used as if it were "nothing stored". Every product method that takes the <c>Value</c> of a
    /// <see cref="HistoryRead{T}"/> also reads its flag (<c>CouldNotRead</c>, <c>NoteText</c> or
    /// <c>StoreRefused</c>): at least once, and at least once per history read it makes. A method that only hands
    /// the <c>HistoryRead</c> on (returns it, passes it to another method, stores it) takes no <c>Value</c> and owes
    /// nothing here; the method that finally unwraps it does.
    ///
    /// <para><b>HOW THE SET IS FOUND: FROM THE IL, with no pinned count</b> (<see cref="U3IlGraph"/>). A history
    /// read is a call of any product method whose return type is <c>HistoryRead&lt;T&gt;</c> or a Task of one (the
    /// set HistoryReadCensusTests holds from the store's side), found by its resolved return type, never by name.
    /// A state machine and a lambda count as the method a person wrote. Rows in <see cref="Exempt"/> are keyed by
    /// the method's full name, with the reason.</para>
    ///
    /// <para><b>WHAT IT PROVES, AND WHAT IT DOES NOT.</b> It proves the caller ASKS whether the read failed. It does
    /// NOT prove what the caller then shows: a method that reads the flag, logs a warning and still prints "none"
    /// (W7-01, W7-03) is green here. That half is proved per caller, by a test on a damaged store copy that reads
    /// the page, the PDF or the payload. The match is by COUNT inside one method, not by data flow: two flag reads
    /// on one result and none on another are not told apart. It reads Release IL (the shared build-configuration
    /// guard refuses anything else).</para>
    /// </summary>
    public sealed class HistoryReadCallerCensusTests
    {
        private readonly ITestOutputHelper _out;

        public HistoryReadCallerCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>
        /// Methods that take a <c>Value</c> with fewer flag reads than this census asks for, and are still honest,
        /// keyed by <c>Namespace.Type.Method</c>, with the reason. A row the census no longer finds is stale.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SQLTriage.Data.Services.CodeHotspotsCacheService.LatestCaptureTimes"] = FoldingTestConvenience,
            ["SQLTriage.Data.Services.CodeHotspotsCacheService.HasDelta"] = FoldingTestConvenience,
            // W2R2 (lane antigravity-waves-1-7-land, brief "A2 wave 2 rulings"; K7 W7-19 "policy as base: record only").
            ["SQLTriage.Data.Services.ScheduledTaskEngine.RestoreLastExecutionTimes"] =
                "runs as due by policy, W7-19: at start a last run that could not be read restores no time for that task, "
                + "so the task runs when it is next due; nothing here is shown as 'none'. The check before each run "
                + "(StillDueAfterDurableCheck) reads CouldNotRead itself and logs that the task runs as due.",
        };

        private const string FoldingTestConvenience =
            "an internal test convenience that folds on purpose (ReadCaptureTimes / ReadHasDelta unwrapped); no product "
            + "method may call it, which HistoryReadCensusTests.No_product_method_calls_the_code_hotspots_folding_wrappers proves";

        private static bool IsHistoryReadType(Type? t) =>
            t != null && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(HistoryRead<>);

        private static bool ReturnsHistoryRead(MethodBase m)
        {
            if (m is not MethodInfo mi) return false;
            var t = mi.ReturnType;
            if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) || t.GetGenericTypeDefinition() == typeof(ValueTask<>)))
                t = t.GetGenericArguments()[0];
            return IsHistoryReadType(t);
        }

        /// <summary>HistoryRead's own factories and members are not history reads.</summary>
        private static bool IsHistoryReadMember(MethodBase m) =>
            m.DeclaringType == typeof(HistoryRead) || IsHistoryReadType(m.DeclaringType);

        private static bool IsFlagRead(MethodBase m) =>
            IsHistoryReadType(m.DeclaringType)
            && (m.Name == "get_CouldNotRead" || m.Name == "get_NoteText" || m.Name == "get_StoreRefused");

        /// <summary>A lambda's compiled body: the compiler names it <c>&lt;Owner&gt;b__N</c>. The graph records the
        /// <c>ldftn</c> that takes it as a call, so without this test a lambda that returns a HistoryRead counts as
        /// a history read of its own.</summary>
        internal static bool IsClosureBody(MethodBase m) => m.Name.Contains(">b__", StringComparison.Ordinal);

        private static bool IsValueRead(MethodBase m) => IsHistoryReadType(m.DeclaringType) && m.Name == "get_Value";

        internal sealed record Caller(string Name, List<string> Reads, int ValueReads, int FlagReads)
        {
            /// <summary>Takes a Value, and asks less often than it reads (at least once is always owed).</summary>
            public bool Folds => ValueReads > 0 && FlagReads < Math.Max(Reads.Count, 1);
        }

        /// <summary>Every product method (outside HistoryRead itself) that makes a history read or takes a
        /// <c>Value</c>, with its counts.</summary>
        internal static List<Caller> FindCallers(U3IlGraph g)
        {
            var reads = new Dictionary<MethodBase, List<string>>();
            var values = new Dictionary<MethodBase, int>();
            var flags = new Dictionary<MethodBase, int>();

            foreach (var (owner, call) in g.CallersOf(m => g.IsProduct(m) && ReturnsHistoryRead(m) && !IsHistoryReadMember(m)))
            {
                // A1-G05: a lambda that returns a HistoryRead (Task.Run(() => store.Read())) is not a second read.
                // Its body is folded into the method that wrote it, so the read inside it is already counted there.
                if (IsClosureBody(call.Callee)) continue;
                if (!reads.TryGetValue(owner, out var list)) reads[owner] = list = new List<string>();
                list.Add(U3IlGraph.Name(call.Callee));
            }
            foreach (var (owner, _) in g.CallersOf(IsValueRead))
                values[owner] = values.TryGetValue(owner, out var n) ? n + 1 : 1;
            foreach (var (owner, _) in g.CallersOf(IsFlagRead))
                flags[owner] = flags.TryGetValue(owner, out var n) ? n + 1 : 1;

            var callers = new List<Caller>();
            foreach (var owner in reads.Keys.Concat(values.Keys).Distinct())
            {
                if (IsHistoryReadMember(owner)) continue;
                callers.Add(new Caller(
                    U3IlGraph.Name(owner),
                    reads.TryGetValue(owner, out var r) ? r : new List<string>(),
                    values.TryGetValue(owner, out var v) ? v : 0,
                    flags.TryGetValue(owner, out var f) ? f : 0));
            }
            return callers;
        }

        [Fact]
        public void Every_method_that_takes_a_history_read_Value_also_reads_its_could_not_read_flag()
        {
            var product = typeof(HistoryRead).Assembly;
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                product, _out, "the get_Value and flag-getter call instructions of each caller's compiled body");

            var callers = FindCallers(U3IlGraph.For(product));
            foreach (var c in callers.OrderBy(c => c.Name, StringComparer.Ordinal))
                _out.WriteLine($"{(c.Folds ? "FOLDS " : "ok    ")} {c.Name}: history reads {c.Reads.Count}, Value {c.ValueReads}, flag {c.FlagReads}"
                    + (c.Reads.Count > 0 ? "  [" + string.Join(", ", c.Reads.Distinct(StringComparer.Ordinal)) + "]" : ""));

            // Liveness: the walk finds history reads, a caller that asks, and a caller outside the stores.
            Assert.Contains(callers, c => c.Reads.Count > 0);
            Assert.Contains(callers, c => c.ValueReads > 0 && c.FlagReads > 0);
            Assert.Contains(callers, c => c.Reads.Count > 0 && c.Name.StartsWith("SQLTriage.Pages.", StringComparison.Ordinal));

            var folding = callers.Where(c => c.Folds).ToList();
            var foldingNames = folding.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

            var problems = new List<string>();
            problems.AddRange(folding.Where(c => !Exempt.ContainsKey(c.Name)).OrderBy(c => c.Name, StringComparer.Ordinal)
                .Select(c => $"VALUE WITHOUT THE FLAG: {c.Name} takes HistoryRead.Value {c.ValueReads} time(s), makes {c.Reads.Count} history "
                           + $"read(s) [{string.Join(", ", c.Reads.Distinct(StringComparer.Ordinal))}] and reads a flag {c.FlagReads} time(s). "
                           + "Test CouldNotRead (or show NoteText) for each read before its Value is used, and show could-not-read, "
                           + "never \"none\"; a method that is honest another way gets a row in Exempt with the reason."));
            problems.AddRange(Exempt.Keys.Where(k => !foldingNames.Contains(k)).OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => $"STALE ROW {k}: the census no longer finds this method folding (it reads the flag now, or it moved). Remove the row."));
            problems.AddRange(Exempt.Where(kv => kv.Value.Trim().Length < 20).Select(kv => $"ROW {kv.Key}: say why the method is honest"));

            Assert.True(problems.Count == 0, "History-read caller census (K7b):\n" + string.Join("\n", problems));
        }

        private static Func<HistoryRead<int>> SpecimenLambda(int seed) => () => HistoryRead.Read(seed);

        /// <summary>A1-G05 row: a lambda body is told from a method a person named, and no caller's list of history
        /// reads holds one (so one read wrapped in a lambda owes ONE flag read, not two).</summary>
        [Fact]
        public void A_lambda_that_returns_a_history_read_is_not_counted_as_a_read()
        {
            var lambda = SpecimenLambda(1).Method;
            _out.WriteLine("specimen lambda body: " + lambda.DeclaringType?.FullName + "." + lambda.Name);
            Assert.True(ReturnsHistoryRead(lambda), "the specimen lambda returns a HistoryRead, as the product ones do");
            Assert.True(IsClosureBody(lambda));
            Assert.False(IsClosureBody(typeof(HistoryReadCallerCensusTests).GetMethod(nameof(FindCallers), BindingFlags.NonPublic | BindingFlags.Static)!));

            var product = typeof(HistoryRead).Assembly;
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                product, _out, "the ldftn of each lambda that returns a HistoryRead");
            var g = U3IlGraph.For(product);
            Assert.Contains(g.CallersOf(m => g.IsProduct(m) && ReturnsHistoryRead(m) && IsClosureBody(m)), _ => true);   // liveness: the shape exists
            Assert.DoesNotContain(FindCallers(g).SelectMany(c => c.Reads), r => r.Contains(">b__", StringComparison.Ordinal));
        }
    }
}
