/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (K12, lane antigravity-waves-1-7-land; first held by
    /// <c>replace-move-sites-survive-a-transient-handle</c>): every replace, move or overwriting copy of a file
    /// another process can hold goes through <see cref="AtomicFileMover"/> (one retry policy); retries never nest; no
    /// caller sleeps through a retry while holding a lock others wait on, unless the hold is bounded and stated; an
    /// <c>async</c> caller uses the awaiting form.
    ///
    /// <para><b>TWO ENUMERATORS, both structural.</b> (1) From the IL of the compiled <c>SQLTriage</c> assembly:
    /// every direct <c>File.Move</c>, <c>File.Replace</c> and overwriting <c>File.Copy</c> call lives in a shared
    /// mover, or in a registered site with its reason, and a registered member holds EXACTLY ONE such call, of the
    /// registered kind (W6-06: a second raw move added inside an exempt method goes red, and a row whose member no
    /// longer makes the call is stale). (2) From the syntax trees (<see cref="ProductSyntaxSources"/>): every call of a
    /// retrying mover is checked for an enclosing retry loop, an enclosing lock and an enclosing <c>async</c>
    /// function, and every <c>Thread.Sleep</c> for an enclosing lock. Rows are keyed
    /// <c>path::Type.Member | call text</c>, never an ordinal.</para>
    ///
    /// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> The IL arm decides "overwriting" from the constant loaded
    /// just before the <c>File.Copy(string, string, bool)</c> call; a variable there counts as overwriting. The
    /// syntax arm does not bind symbols: a mover call is matched by its method name, and "under a lock" means inside
    /// a <c>lock</c> statement of the same function, or in a method that the SAME TYPE calls by name from inside one
    /// (followed through that type's own methods). A lock held by another type's caller, a <c>SemaphoreSlim</c> or a
    /// <c>Monitor.Enter</c> is not seen. A retry loop is a <c>for</c>, <c>while</c> or <c>do</c> around a
    /// <c>try</c> with a <c>catch</c> that holds the call; a <c>foreach</c> is a walk over items and is not one.</para>
    ///
    /// <para><b>PINS NO PRODUCT TOTAL.</b> Membership in explicit allow-sets and positive controls only. The class
    /// no longer carries [PinsNoProductNumber]: its syntax census reads the Razor documents from the product's PDB
    /// through <see cref="ProductSyntaxSources.Read"/>, which calls the shared build-configuration guard
    /// (ProductAssemblyBuildConfiguration), so the type is guarded instead (ProductCountGuardCensusTests).</para>
    /// </summary>
    public sealed class TransientHandleReplaceMoveCensusTests
    {
        private const string FileMove = "System.IO.File.Move";
        private const string FileReplace = "System.IO.File.Replace";
        private const string FileCopyOver = "System.IO.File.Copy(overwrite)";

        private readonly ITestOutputHelper _out;

        public TransientHandleReplaceMoveCensusTests(ITestOutputHelper output) => _out = output;

        // ── (1) THE IL CENSUS ────────────────────────────────────────────────────────────────────────

        /// <summary>The shared movers and the direct sinks each must hold (the positive control).</summary>
        private static readonly IReadOnlyDictionary<string, string[]> SharedMovers = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["SQLTriage.Data.AtomicFileMover.MoveOverTarget"] = new[] { FileMove },
            // Round A3-5 (row A3-5-L1): the one-attempt rename, for a caller with its own short retry loop whose readers
            // must never find the name absent (HostEngineLeaseWriter.Write). It does not retry, so it is NOT in RetryingMovers.
            ["SQLTriage.Data.AtomicFileMover.MoveOverTargetOnce"] = new[] { FileMove },
            ["SQLTriage.Data.AtomicFileMover.MoveOverTargetAsync"] = new[] { FileMove },
            ["SQLTriage.Data.AtomicFileMover.ReplaceOverTarget"] = new[] { FileReplace, FileMove },
            ["SQLTriage.Data.AtomicFileMover.ReplaceOverTargetOnce"] = new[] { FileReplace, FileMove },
            ["SQLTriage.Data.AtomicFileMover.CopyOverTarget"] = new[] { FileCopyOver },
        };

        internal sealed record ExemptSite(string Sink, string Why);

        /// <summary>
        /// Sites that are NOT a temp-then-replace of a live file (setting an unreadable file aside, archiving a retired
        /// key, a one-shot migration, a copy to a new name), where the shared retry does not apply. Keyed by
        /// TypeFullName.MethodName; each names the ONE sink the member holds. The census reds a member that holds
        /// any other direct sink, or more than one call, and a row whose member no longer makes the call.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, ExemptSite> RegisteredNonReplaceSites =
            new Dictionary<string, ExemptSite>(StringComparer.Ordinal)
            {
                ["SQLTriage.Data.KeyAsideLifecycle.SetAside"] = new(FileMove,
                    "Moves an unreadable or wrong-length DPAPI key file to a timestamped .corrupt- aside."),
                ["SQLTriage.Data.SqliteCipherHelper.TryClearDbFile"] = new(FileMove,
                    "Moves an unopenable database to a timestamped .pre-reinit- aside inside its own retry loop."),
                ["SQLTriage.Data.SqliteCipherHelper.MoveSidecarsBeside"] = new(FileMove,
                    "Moves -wal/-shm/-journal siblings beside a .pre-reinit- aside."),
                ["SQLTriage.Data.Services.Portal.PortalPublishRunner.MigrateLegacySettings"] = new(FileMove,
                    "One-shot rename of legacy per-user settings to .migrated-yyyy-MM-dd (no overwrite)."),
                ["SQLTriage.Data.Services.Portal.Export.DpapiKeyStore.Archive"] = new(FileMove,
                    "Export key custody: archives the retiring key under its fingerprint (no overwrite)."),
                ["SQLTriage.Data.Services.Portal.Export.DpapiKeyStore.SetAside"] = new(FileMove,
                    "Export key custody: moves an unreadable export key aside (no overwrite)."),
                ["SQLTriage.Data.Services.Licensing.LicenseService.RetireRevokedLeaseFiles"] = new(FileMove,
                    "Licensing: renames revoked active lease files to .revoked."),
                ["SQLTriage.Data.Services.Licensing.LicenseService.RenameRejected"] = new(FileMove,
                    "Licensing: zeros and renames a rejected key file."),
                // K12, S3-14: File.Copy with overwrite is a replace of its target. This one is not: the target name
                // carries a UTC stamp to the second, so it is a new file except within one second of a previous copy
                // of the same damaged file, and then both copies hold the same bytes.
                ["SQLTriage.Data.ConfigFileHelper.QuarantineUnreadableFile"] = new(FileCopyOver,
                    "Copies a config file that would not parse to a NEW name stamped to the second; nothing live is replaced."),
                ["SQLTriage.Data.DashboardConfigService.Load"] = new(FileCopyOver,
                    "Copies a dashboard config that would not deserialize to a NEW .corrupt.<stamp to the second>.json name; nothing live is replaced."),
            };

        /// <summary>Members an earlier lane moved onto the shared mover: none may make a direct sink call again.
        /// Two names were corrected here (K12): the lease writer is HostEngineLeaseWriter.Write and the script
        /// download is DownloadScriptUpdatesAsync; the names first listed matched no member, so they checked nothing.</summary>
        private static readonly string[] MigratedNonRestrictedCallers =
        {
            "SQLTriage.Data.AuditChainWitness.Write",
            "SQLTriage.Data.DurableFileReplace.Write",
            "SQLTriage.Data.Services.AlertEvaluationService.WriteStoreLocked",
            "SQLTriage.Data.Services.AlertEvaluationService.WriteHeartbeat",
            "SQLTriage.Data.Services.HostEngineLeaseWriter.Write",
            "SQLTriage.Data.Services.HttpsCertificateStore.Save",
            "SQLTriage.Data.Services.PanelMetricsService.OnFlushTick",
            "SQLTriage.Data.Services.Portal.IdentityManifestExporter.WriteAtomicAsync",
            "SQLTriage.Data.Services.Portal.OutboxUploader.SaveState",
            "SQLTriage.Data.Services.Portal.PortalOutbox.WriteBytes",
            "SQLTriage.Data.Services.ProcedureChangeRecord.TryOpen",
            "SQLTriage.Data.Services.RemediationWeightStore.Save",
            "SQLTriage.Data.Services.ServerDocumentationService.PersistAsync",
            "SQLTriage.Data.Services.Updates.ScriptUpdateService.DownloadScriptUpdatesAsync",
            "SQLTriage.Data.Services.Updates.ScriptUpdateService.WriteThenMoveAsync",
            "SQLTriage.Data.SqliteCipherHelper.TryInstallExportedStore",
        };

        /// <summary>
        /// The census proper. There is NO allow-list for a temp-then-replace of a live file outside the shared movers:
        /// the four licensing and Export Pack sites that an earlier lane left raw (W6-05; brief ruling R7) are owed
        /// the shared mover's synchronous form, and so are the overwriting copies (S3-14), each through
        /// <c>AtomicFileMover.CopyOverTarget</c> or a row in <see cref="RegisteredNonReplaceSites"/>.
        /// </summary>
        [Fact]
        public void Every_product_FileMove_FileReplace_or_overwriting_FileCopy_routes_through_the_shared_movers_or_a_registered_site()
        {
            var calls = FindDirectSinkCallers(typeof(ConfigFileHelper).Assembly);
            foreach (var kv in calls.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                _out.WriteLine($"DIRECT {kv.Key}: {string.Join(", ", kv.Value.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => s.Key + " x" + s.Value))}");

            // Confirm every migrated non-restricted site no longer emits a direct sink.
            var stillDirect = calls.Keys.Intersect(MigratedNonRestrictedCallers, StringComparer.Ordinal).ToList();
            stillDirect.Should().BeEmpty(
                "migrated non-restricted stores must delegate temp-then-replace moves to AtomicFileMover: "
                + string.Join(", ", stillDirect));

            var unexpected = calls.Keys
                .Where(k => !SharedMovers.ContainsKey(k) && !RegisteredNonReplaceSites.ContainsKey(k))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => k + " [" + string.Join(", ", calls[k].Keys.OrderBy(s => s, StringComparer.Ordinal)) + "]")
                .ToList();

            unexpected.Should().BeEmpty(
                "every direct System.IO.File.Move, File.Replace or overwriting File.Copy in SQLTriage.dll must go through "
                + "AtomicFileMover (MoveOverTarget, MoveOverTargetOnce, MoveOverTargetAsync, CopyOverTarget; ReplaceOverTarget and "
                + "ReplaceOverTargetOnce ONLY for a store whose readers handle a missing name, because a replace leaves the "
                + "target name absent between its two renames: ReplaceLeavesNameAbsentCensusTests) "
                + "or be registered with an explicit reason: " + string.Join(" | ", unexpected));
        }

        /// <summary>
        /// The positive control and the exemption rows (W6-06). The IL walker MUST see every shared mover with its
        /// sinks, so a broken decoder or sink name can never produce an empty-set false green; and every registered
        /// site must hold exactly one call, of its registered sink.
        /// </summary>
        [Fact]
        public void The_shared_movers_are_seen_and_every_registered_site_holds_exactly_its_one_registered_call()
        {
            var product = typeof(ConfigFileHelper).Assembly;
            var calls = FindDirectSinkCallers(product);

            var problems = new List<string>();
            foreach (var mover in SharedMovers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!calls.TryGetValue(mover.Key, out var sinks))
                {
                    problems.Add($"POSITIVE CONTROL: {mover.Key} is not seen making any direct sink call (is it declared?)");
                    continue;
                }
                foreach (var sink in mover.Value)
                    if (!sinks.ContainsKey(sink))
                        problems.Add($"POSITIVE CONTROL: {mover.Key} is not seen calling {sink}");
            }

            foreach (var row in RegisteredNonReplaceSites.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(row.Value.Why))
                    problems.Add($"ROW {row.Key}: say why the shared mover does not apply");

                var typeName = row.Key.Substring(0, row.Key.LastIndexOf('.'));
                if (!calls.TryGetValue(row.Key, out var sinks))
                {
                    // Round A3-6 (ruling A36C-3): a row whose type is absent is skipped ONLY on the community leg and
                    // only when THE ONE RULE (SQLTriage.Tests.Build.CommunityCompiledOut) proves the community build
                    // compiles the member out (Data\Services\Portal\**). This census keeps no list of such types;
                    // on full and full+private an absent type's row is a STALE ROW.
                    if (product.GetType(typeName) == null && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(row.Key, _out))
                        continue;
                    problems.Add($"STALE ROW {row.Key}: the member makes no direct {row.Value.Sink} call any more "
                               + "(renamed, moved, or converted to the shared mover). Remove the row.");
                    continue;
                }

                var other = sinks.Keys.Where(s => s != row.Value.Sink).OrderBy(s => s, StringComparer.Ordinal).ToList();
                if (other.Count > 0)
                    problems.Add($"ROW {row.Key}: registered for {row.Value.Sink}, and the member also calls {string.Join(", ", other)}. "
                               + "A raw replace added inside an exempt member is not exempt: route it through AtomicFileMover.");
                if (sinks.TryGetValue(row.Value.Sink, out var n) && n != 1)
                    problems.Add($"ROW {row.Key}: registered for ONE {row.Value.Sink} call, and the member makes {n}. "
                               + "Read the added call: route it through AtomicFileMover, or split the member so each row names one call.");
                if (!sinks.ContainsKey(row.Value.Sink))
                    problems.Add($"STALE ROW {row.Key}: the member no longer calls {row.Value.Sink}");
            }

            Assert.True(problems.Count == 0, "Replace-move census rows (K12, W6-06):\n" + string.Join("\n", problems));
        }

        /// <summary>Every logical caller (a state machine folded to the method a person wrote) of a direct sink,
        /// with the number of call instructions per sink.</summary>
        private static Dictionary<string, Dictionary<string, int>> FindDirectSinkCallers(Assembly asm) => FindCallers(asm, SinkOf);

        /// <summary>THE IL WALK of this census, with the sink rule passed in: every logical caller (a state machine folded
        /// to the method a person wrote) of a call for which <paramref name="sinkOf"/> answers a name, with the number of
        /// call instructions per name. <paramref name="sinkOf"/> gets the callee and the opcode just before the call.
        /// Shared (round A3-5, row A3-5-L1) with ReplaceLeavesNameAbsentCensusTests, which points it at the calls of
        /// AtomicFileMover.ReplaceOverTarget and ReplaceOverTargetOnce; this census passes <see cref="SinkOf"/>.</summary>
        internal static Dictionary<string, Dictionary<string, int>> FindCallers(Assembly asm, Func<MethodBase, OpCode, string?> sinkOf)
        {
            var owners = StateMachineOwners(asm);
            var callers = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

            foreach (var t in I1ConfigStoreAnalyzer.TypesOf(asm))
            {
                if (t.FullName == null) continue;
                var mod = t.Module;
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null) continue;

                    var instructions = I1ConfigStoreAnalyzer.Decode(il);
                    for (var i = 0; i < instructions.Count; i++)
                    {
                        var ins = instructions[i];
                        if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt) continue;
                        var callee = I1ConfigStoreAnalyzer.Resolve(mod, ins.Token, m);
                        if (callee is null) continue;
                        var sink = sinkOf(callee, i > 0 ? instructions[i - 1].Op : OpCodes.Nop);
                        if (sink == null) continue;

                        var logical = owners.TryGetValue(t, out var asyncOwner) ? asyncOwner : m;
                        var ownerType = logical.DeclaringType;
                        while (ownerType?.DeclaringType != null && ownerType.Name.StartsWith("<", StringComparison.Ordinal))
                            ownerType = ownerType.DeclaringType;

                        var callerName = (ownerType?.FullName ?? "?") + "." + logical.Name;
                        if (!callers.TryGetValue(callerName, out var sinks))
                            callers[callerName] = sinks = new Dictionary<string, int>(StringComparer.Ordinal);
                        sinks[sink] = sinks.TryGetValue(sink, out var n) ? n + 1 : 1;
                    }
                }
            }

            return callers;
        }

        /// <summary>The sink a call is, or null. <c>File.Copy(string, string, bool)</c> is a sink unless the
        /// instruction just before the call loads the constant false (<c>ldc.i4.0</c>): an overwriting copy replaces
        /// its target (S3-14); a copy that refuses to overwrite replaces nothing.</summary>
        private static string? SinkOf(MethodBase callee, OpCode previous)
        {
            if (callee.DeclaringType?.FullName != "System.IO.File") return null;
            switch (callee.Name)
            {
                case "Move": return FileMove;
                case "Replace": return FileReplace;
                case "Copy":
                    if (callee.GetParameters().Length != 3) return null;
                    return previous == OpCodes.Ldc_I4_0 ? null : FileCopyOver;
                default: return null;
            }
        }

        private static Dictionary<Type, MethodBase> StateMachineOwners(Assembly asm)
        {
            var map = new Dictionary<Type, MethodBase>();
            foreach (var t in I1ConfigStoreAnalyzer.TypesOf(asm))
            {
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    try
                    {
                        var a = m.GetCustomAttribute<AsyncStateMachineAttribute>();
                        if (a?.StateMachineType != null) map[a.StateMachineType] = m;
                        var i = m.GetCustomAttribute<IteratorStateMachineAttribute>();
                        if (i?.StateMachineType != null) map[i.StateMachineType] = m;
                    }
                    catch { /* a method that cannot report its attributes folds nothing */ }
                }
            }
            return map;
        }

        // ── (2) THE SYNTAX CENSUS: nested retry, held lock, sync in async ────────────────────────────

        internal const string NestedRetry = "nested-retry";
        internal const string MoverUnderLock = "mover-under-lock";
        internal const string SleepUnderLock = "sleep-under-lock";
        internal const string SyncInAsync = "sync-in-async";

        internal sealed record Site(string Rule, string Key, string Where);

        private static readonly HashSet<string> RetryingMovers = new(StringComparer.Ordinal)
        {
            "MoveOverTarget", "ReplaceOverTarget", "CopyOverTarget",
        };

        /// <summary>A retrying mover call inside a loop with a catch that is NOT a retry of that call. Keyed
        /// <c>path::Type.Member | call text</c>.</summary>
        internal static readonly IReadOnlyDictionary<string, string> NotARetryLoop = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Data/Services/Updates/ScriptUpdateService.cs::ScriptUpdateService.DownloadScriptUpdatesAsync | "
                + "SQLTriage.Data.AtomicFileMover.MoveOverTargetAsync(tmpPath, localPath, System.Threading.CancellationToken.None)"] =
                "the for loop walks the list of updates: each pass downloads and promotes a DIFFERENT script, and its catch "
                + "counts the failure and goes on to the next one; no pass repeats a move",
        };

        /// <summary>A retrying mover call, or a Thread.Sleep, made while a lock is held, where the hold is bounded
        /// and the row says by what and who waits. Keyed <c>path::Type.Member | call text</c>.</summary>
        internal static readonly IReadOnlyDictionary<string, string> BoundedLockHolds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RemediationWeightStoreSaveKey] =
                "Save runs under the store's _lock (SetOverride, SetOverrides): the hold is at most the mover's 1,575 ms of "
                + "retries, and the only waiters are Remediation Tuner page renders reading an override",
            ["Data/Services/Licensing/DemoRunLedger.cs::DemoRunLedger.Save | SQLTriage.Data.AtomicFileMover.MoveOverTarget(tmp, _path)"] =
                "Save's caller holds the ledger's _lock: the hold is at most the mover's 1,575 ms of retries, the waiters are the ledger's own members that take _lock, and the write stays synchronous because a licensing write is never cancellable (brief R7)",
            ["Data/AuditLogService.cs::AuditLogService.OpenAuditFileForRead | Thread.Sleep(AuditReadRetryDelaysMs[attempt])"] =
                "retries ONLY a sharing or lock violation, twice at most (50 ms then 150 ms, 200 ms per file); the newest segment is read under the append lock, so the waiters are audit writers; the retry lets a reader stand beside another process's append instead of reporting the chain broken",
            ["Data/Services/AlertEvaluationService.cs::AlertEvaluationService.WriteStoreLocked | Thread.Sleep(StoreWriteBackoffMs[attempt - 1])"] =
                "under _storeLock: at most three sleeps, 20 + 60 + 180 ms (StoreWriteAttempts is 4), around the one-attempt mover; the waiters are the engine's other members that take _storeLock, and an error that is not an IOException ends the loop at once",
            ["Data/Services/HostEngineLease.cs::HostEngineLeaseWriter.Write | Thread.Sleep(LeaseWriteRetryDelayMs)"] =
                "under the writer's _gate: at most LeaseWriteRetries (5) sleeps of 20 ms, 100 ms in all, around the one-attempt mover; the waiters are the heartbeat, SetPorts and Dispose, and after that the next heartbeat retries",
            // Round A3-5 (row A3-5-L1): the reader's wait for a live host's lease whose name is missing.
            ["Data/Services/HostRole.cs::HostRole.Evaluate | Thread.Sleep(LeaseMissingRetryDelayMs)"] =
                "under HostRole.CacheLock through Status(): at most LeaseMissingRetries (25) sleeps of 50 ms, 1,250 ms in all, and ONLY when the host lock is Held and the lease name is missing (a live host is mid-rename); with no live host there is no sleep. The waiters are every gated tick and every page that calls Status()",
        };

        /// <summary>A synchronous retrying mover call inside an async function that must stay synchronous (brief
        /// ruling R7: licensing and Export Pack writes are never cancellable). Keyed <c>path::Type.Member | call text</c>.</summary>
        internal static readonly IReadOnlyDictionary<string, string> SyncInAsyncAllowed = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Data/Services/Portal/Export/ExportPackBuilder.cs::ExportPackBuilder.WriteAtomicAsync | "
                + "SQLTriage.Data.AtomicFileMover.MoveOverTarget(temp, path)"] =
                "brief ruling R7: an Export Pack write is never cancelled between retries, so the promote uses the synchronous mover on purpose",
        };

        internal const string RemediationWeightStoreSaveKey =
            "Data/Services/RemediationWeightStore.cs::RemediationWeightStore.Save | "
            + "SQLTriage.Data.AtomicFileMover.MoveOverTarget(tmp, _overridePath)";

        private static string SimpleNameOf(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => "",
        };

        /// <summary>The rightmost name of the thing a member is accessed on: <c>Thread</c> for
        /// <c>System.Threading.Thread.Sleep</c>.</summary>
        private static string ReceiverNameOf(ExpressionSyntax expression) =>
            expression is MemberAccessExpressionSyntax access ? SimpleNameOf(access.Expression) : "";

        /// <summary>The name a type calls on ITSELF: <c>Save()</c> or <c>this.Save()</c>; empty for a call on
        /// anything else.</summary>
        private static string OwnCallNameOf(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax access when access.Expression is ThisExpressionSyntax => access.Name.Identifier.ValueText,
            _ => "",
        };

        private static bool IsFunction(SyntaxNode n) =>
            n is BaseMethodDeclarationSyntax || n is LocalFunctionStatementSyntax
            || n is AnonymousFunctionExpressionSyntax || n is AccessorDeclarationSyntax;

        private static bool IsAsyncFunction(SyntaxNode n) => n switch
        {
            MethodDeclarationSyntax m => m.Modifiers.Any(SyntaxKind.AsyncKeyword),
            LocalFunctionStatementSyntax l => l.Modifiers.Any(SyntaxKind.AsyncKeyword),
            AnonymousFunctionExpressionSyntax a => a.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword),
            _ => false,
        };

        /// <summary>The methods of one type that the type calls by name from inside a <c>lock</c> statement, followed
        /// through the type's own methods.</summary>
        private static HashSet<string> MethodsCalledUnderLock(TypeDeclarationSyntax type)
        {
            var methods = type.Members.OfType<MethodDeclarationSyntax>()
                .GroupBy(m => m.Identifier.ValueText, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var under = new HashSet<string>(StringComparer.Ordinal);
            var todo = new Queue<string>();

            foreach (var lk in type.DescendantNodes().OfType<LockStatementSyntax>())
            {
                if (lk.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() != type) continue;
                foreach (var inv in lk.Statement.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    var name = OwnCallNameOf(inv.Expression);
                    if (name.Length > 0 && methods.ContainsKey(name) && under.Add(name)) todo.Enqueue(name);
                }
            }

            while (todo.Count > 0)
            {
                foreach (var method in methods[todo.Dequeue()])
                    foreach (var inv in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        var name = OwnCallNameOf(inv.Expression);
                        if (name.Length > 0 && methods.ContainsKey(name) && under.Add(name)) todo.Enqueue(name);
                    }
            }
            return under;
        }

        /// <summary>Every finding of the three rules in the given trees. <c>Data/AtomicFileMover.cs</c> itself is not
        /// read: its loops and sleeps ARE the one retry policy.</summary>
        internal static List<Site> FindSites(IEnumerable<ProductSyntaxSources.Source> sources)
        {
            var found = new List<Site>();
            foreach (var s in sources)
            {
                if (s.Path == "Data/AtomicFileMover.cs") continue;
                var root = s.Tree.GetRoot();
                var underLockByType = new Dictionary<TypeDeclarationSyntax, HashSet<string>>();

                foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = SimpleNameOf(inv.Expression);
                    var mover = RetryingMovers.Contains(name);
                    var awaitingMover = name == "MoveOverTargetAsync";
                    var sleep = name == "Sleep" && ReceiverNameOf(inv.Expression) == "Thread";
                    if (!mover && !awaitingMover && !sleep) continue;

                    var key = s.Path + "::" + ProductSyntaxSources.MemberOf(inv) + " | " + ProductSyntaxSources.Collapse(inv.ToString());
                    var where = ProductSyntaxSources.Where(s, inv);

                    // Walk out to the function the call is written in.
                    var inCatchingTry = false;
                    var inRetryLoop = false;
                    var inLock = false;
                    SyntaxNode? function = null;
                    for (var n = inv.Parent; n != null; n = n.Parent)
                    {
                        if (n is TryStatementSyntax t && t.Catches.Count > 0 && t.Block.Span.Contains(inv.Span)) inCatchingTry = true;
                        if ((n is ForStatementSyntax || n is WhileStatementSyntax || n is DoStatementSyntax) && inCatchingTry) inRetryLoop = true;
                        if (n is LockStatementSyntax) inLock = true;
                        if (IsFunction(n)) { function = n; break; }
                    }

                    if (!inLock)
                    {
                        var type = inv.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                        var method = inv.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                        if (type != null && method != null)
                        {
                            if (!underLockByType.TryGetValue(type, out var under))
                                underLockByType[type] = under = MethodsCalledUnderLock(type);
                            inLock = under.Contains(method.Identifier.ValueText);
                        }
                    }

                    if ((mover || awaitingMover) && inRetryLoop) found.Add(new Site(NestedRetry, key, where));
                    if (mover && inLock) found.Add(new Site(MoverUnderLock, key, where));
                    if (sleep && inLock) found.Add(new Site(SleepUnderLock, key, where));
                    if (mover && function != null && IsAsyncFunction(function)) found.Add(new Site(SyncInAsync, key, where));
                }
            }
            return found;
        }

        [Fact]
        public void No_caller_nests_a_retry_around_the_mover_holds_a_lock_through_it_unstated_or_blocks_an_async_method_on_it()
        {
            var found = FindSites(ProductSyntaxSources.Read(_out));
            foreach (var f in found.OrderBy(f => f.Rule, StringComparer.Ordinal).ThenBy(f => f.Key, StringComparer.Ordinal))
                _out.WriteLine($"{f.Rule}  {f.Where}  {f.Key}");

            // Liveness: the walk reaches a mover call that is under a lock only through the type's own caller.
            Assert.Contains(found, f => f.Rule == MoverUnderLock && f.Key == RemediationWeightStoreSaveKey);

            var problems = CallSiteProblems(found, NotARetryLoop, BoundedLockHolds, SyncInAsyncAllowed);
            Assert.True(problems.Count == 0, "Mover call-site census (K12):\n" + string.Join("\n", problems));
        }

        /// <summary>
        /// What the found sites and the three tables owe each other: a site with no row, and a row with no site.
        /// <c>BoundedLockHolds</c> is ONE table read by TWO rules (mover-under-lock and sleep-under-lock), so a row
        /// in it is stale only when NEITHER rule finds its site (A1-G06: judged per rule, every row was stale under
        /// the other rule and the census could never go green).
        /// </summary>
        internal static List<string> CallSiteProblems(IReadOnlyList<Site> found, IReadOnlyDictionary<string, string> notARetryLoop,
            IReadOnlyDictionary<string, string> boundedLockHolds, IReadOnlyDictionary<string, string> syncInAsyncAllowed)
        {
            var problems = new List<string>();
            void Sites(string rule, IReadOnlyDictionary<string, string> rows, string owed) =>
                problems.AddRange(found.Where(f => f.Rule == rule && !rows.ContainsKey(f.Key))
                    .OrderBy(f => f.Key, StringComparer.Ordinal)
                    .Select(f => $"{rule.ToUpperInvariant()} at {f.Where}: {f.Key}. {owed}"));
            void Rows(string table, IReadOnlyDictionary<string, string> rows, params string[] rules)
            {
                var keys = found.Where(f => rules.Contains(f.Rule)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                problems.AddRange(rows.Keys.Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal)
                    .Select(k => $"STALE ROW ({table}) {k}: no such site any more (the call text or its member changed). Remove or re-key it."));
                problems.AddRange(rows.Where(kv => kv.Value.Trim().Length < 20).Select(kv => $"ROW ({table}) {kv.Key}: say why"));
            }

            Sites(NestedRetry, notARetryLoop,
                "A retrying mover inside the caller's own retry loop multiplies the two waits. Keep ONE level: call a "
                + "one-attempt form inside the loop, or drop the loop. The one-attempt forms: AtomicFileMover.MoveOverTargetOnce "
                + "(one rename over the target), and AtomicFileMover.ReplaceOverTargetOnce ONLY for a store whose readers "
                + "handle a missing name (a replace leaves the target name absent between its two renames; "
                + "ReplaceLeavesNameAbsentCensusTests needs a row for its caller). A loop that is not a retry gets a "
                + "row in NotARetryLoop.");
            Sites(MoverUnderLock, boundedLockHolds,
                "The mover can wait 1,575 ms, and the lock is held for all of it. Write outside the lock from a snapshot, or "
                + "state the bound and who waits in BoundedLockHolds.");
            Sites(SleepUnderLock, boundedLockHolds,
                "A sleep while a lock is held makes every waiter sleep too. Sleep outside the lock, or state the bound and "
                + "who waits in BoundedLockHolds.");
            Sites(SyncInAsync, syncInAsyncAllowed,
                "A synchronous mover call in an async function blocks a thread for up to 1,575 ms. Await "
                + "AtomicFileMover.MoveOverTargetAsync(temp, path, ct); a write that must never be cancelled (licensing, "
                + "Export Pack: brief R7) gets a row in SyncInAsyncAllowed.");

            Rows(nameof(NotARetryLoop), notARetryLoop, NestedRetry);
            Rows(nameof(BoundedLockHolds), boundedLockHolds, MoverUnderLock, SleepUnderLock);
            Rows(nameof(SyncInAsyncAllowed), syncInAsyncAllowed, SyncInAsync);
            return problems;
        }

        /// <summary>A1-G06 rows: a BoundedLockHolds row for a mover site and one for a sleep site are both live; a
        /// row neither rule finds is stale once; a site with no row is still owed one.</summary>
        [Fact]
        public void A_row_in_the_shared_lock_hold_table_is_stale_only_when_neither_rule_finds_its_site()
        {
            const string Why = "the hold is bounded by the mover's retries and only page renders wait";
            var none = new Dictionary<string, string>(StringComparer.Ordinal);
            var found = new List<Site>
            {
                new(MoverUnderLock, "Store.cs::Store.Save | AtomicFileMover.MoveOverTarget(tmp, path)", "Store.cs:9"),
                new(SleepUnderLock, "Store.cs::Store.Open | Thread.Sleep(5)", "Store.cs:14"),
            };
            var holds = new Dictionary<string, string>(StringComparer.Ordinal) { [found[0].Key] = Why, [found[1].Key] = Why };

            Assert.Empty(CallSiteProblems(found, none, holds, none));

            holds["Store.cs::Store.Gone | Thread.Sleep(1)"] = Why;
            var stale = Assert.Single(CallSiteProblems(found, none, holds, none));
            Assert.StartsWith("STALE ROW (BoundedLockHolds) Store.cs::Store.Gone", stale, StringComparison.Ordinal);

            holds.Remove("Store.cs::Store.Gone | Thread.Sleep(1)");
            holds.Remove(found[1].Key);
            var owed = Assert.Single(CallSiteProblems(found, none, holds, none));
            Assert.StartsWith("SLEEP-UNDER-LOCK at Store.cs:14", owed, StringComparison.Ordinal);
        }

        /// <summary>The three rules on a fixture, so the enumerator is proved on shapes it must find and shapes it
        /// must leave alone.</summary>
        [Fact]
        public void The_call_site_rules_find_a_nested_retry_a_held_lock_and_a_sync_call_in_an_async_method()
        {
            const string code = @"
class Store
{
    private readonly object _lock = new object();
    void Retry()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { AtomicFileMover.ReplaceOverTarget(tmp, path, null); return; }
            catch (System.IO.IOException) { System.Threading.Thread.Sleep(10); }
        }
    }
    void Once()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { AtomicFileMover.ReplaceOverTargetOnce(tmp, path, null); return; }
            catch (System.IO.IOException) { }
        }
    }
    void Each()
    {
        foreach (var f in files) { try { AtomicFileMover.MoveOverTarget(f, path); } catch { } }
    }
    void Set() { lock (_lock) { Save(); } }
    void Save() { Inner(); }
    void Inner() { AtomicFileMover.MoveOverTarget(tmp, path); Thread.Sleep(5); }
    void Free() { AtomicFileMover.MoveOverTarget(tmp, other); }
    async Task PersistAsync() { await Task.Yield(); AtomicFileMover.MoveOverTarget(tmp, path); }
    async Task GoodAsync(CancellationToken ct) { await AtomicFileMover.MoveOverTargetAsync(tmp, path, ct); }
    async Task OffThreadAsync() { await Task.Run(() => AtomicFileMover.MoveOverTarget(tmp, path)); }
}";
            var source = new ProductSyntaxSources.Source("Store.cs", CSharpSyntaxTree.ParseText(code, path: "Store.cs"), false);
            var found = FindSites(new[] { source }).Select(f => f.Rule + " " + f.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();

            Assert.Equal(new[]
            {
                "mover-under-lock Store.cs::Store.Inner | AtomicFileMover.MoveOverTarget(tmp, path)",
                "nested-retry Store.cs::Store.Retry | AtomicFileMover.ReplaceOverTarget(tmp, path, null)",
                "sleep-under-lock Store.cs::Store.Inner | Thread.Sleep(5)",
                "sync-in-async Store.cs::Store.PersistAsync | AtomicFileMover.MoveOverTarget(tmp, path)",
            }, found);
        }
    }

    /// <summary>
    /// BEHAVIOUR of the shared mover's forms added by K12 (lane antigravity-waves-1-7-land):
    /// <c>MoveOverTargetAsync</c> (W6-16), <c>ReplaceOverTargetOnce</c> (W6-04) and <c>CopyOverTarget</c> (S3-14),
    /// and by round A3-5 (row A3-5-L1): <c>MoveOverTargetOnce</c>,
    /// each against a REAL held handle. The members are reached by reflection so this file builds on a tree that
    /// does not have them yet (there every test fails on "is not declared"). The census of who calls them is
    /// <see cref="TransientHandleReplaceMoveCensusTests"/>.
    /// </summary>
    public sealed class AtomicFileMoverFormsTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-mover-" + Guid.NewGuid().ToString("N"));

        public AtomicFileMoverFormsTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
        }

        // ── BEHAVIOUR: the shared mover's new forms (reached by reflection so the base builds) ───────

        private static MethodInfo Mover(string name)
        {
            var method = typeof(AtomicFileMover).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            Assert.True(method != null, $"AtomicFileMover.{name} is not declared (K12, lane antigravity-waves-1-7-land)");
            return method!;
        }

        private (string Target, string Temp) OldTargetAndNewTemp(string name)
        {
            var target = Path.Combine(_root, name);
            var temp = target + ".tmp";
            File.WriteAllText(target, "old");
            File.WriteAllText(temp, "new");
            return (target, temp);
        }

        /// <summary>Closes <paramref name="handle"/> after <paramref name="afterMs"/> on its own thread (not the pool,
        /// so a stalled pool cannot hold it past the retries).</summary>
        private static Thread ReleaseLater(FileStream handle, int afterMs)
        {
            var thread = new Thread(() => { Thread.Sleep(afterMs); handle.Dispose(); }) { IsBackground = true };
            thread.Start();
            return thread;
        }

        /// <summary>K12 shape row "cancelled between retries": the temp is deleted, the target is unchanged, and the
        /// caller gets the cancellation. RED on the base: the method is absent.</summary>
        [Fact]
        public async Task MoveOverTargetAsync_cancelled_between_retries_deletes_the_temp_leaves_the_target_and_throws_the_cancellation()
        {
            var move = Mover("MoveOverTargetAsync");
            var (target, temp) = OldTargetAndNewTemp("cancelled.json");

            using var cts = new CancellationTokenSource();
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                cts.CancelAfter(TimeSpan.FromMilliseconds(120));
                var task = (Task)move.Invoke(null, new object[] { temp, target, cts.Token, true })!;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            }

            Assert.False(File.Exists(temp), "a cancelled move must leave no temp file behind");
            Assert.Equal("old", File.ReadAllText(target));
        }

        /// <summary>K12 shape row "handle held 0.5 s": retried, then moved, with no thread blocked.</summary>
        [Fact]
        public async Task MoveOverTargetAsync_over_a_target_held_for_a_moment_moves_once_the_handle_closes()
        {
            var move = Mover("MoveOverTargetAsync");
            var (target, temp) = OldTargetAndNewTemp("held.json");

            var handle = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);
            var release = ReleaseLater(handle, 400);
            var clock = Stopwatch.StartNew();
            await (Task)move.Invoke(null, new object[] { temp, target, CancellationToken.None, true })!;
            clock.Stop();
            release.Join();

            Assert.Equal("new", File.ReadAllText(target));
            Assert.False(File.Exists(temp));
            Assert.True(clock.ElapsedMilliseconds >= 350, $"the first move met the held target and waited ({clock.ElapsedMilliseconds} ms)");
        }

        /// <summary>K12, W6-04: the one-attempt form does NOT retry, so a caller that keeps its own retry loop has
        /// one level of waiting. A held target fails at once, with both files as they were.</summary>
        [Fact]
        public void ReplaceOverTargetOnce_does_not_retry_a_held_target()
        {
            var once = Mover("ReplaceOverTargetOnce");
            var (target, temp) = OldTargetAndNewTemp("once.json");

            Exception? thrown;
            long elapsed;
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var clock = Stopwatch.StartNew();
                thrown = Record.Exception(() => once.Invoke(null, new object?[] { temp, target, null, false }));
                elapsed = clock.ElapsedMilliseconds;
            }

            Assert.IsType<TargetInvocationException>(thrown);
            Assert.True(elapsed < 1000, $"one attempt, no 1,575 ms of retries (took {elapsed} ms)");
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Equal("new", File.ReadAllText(temp));

            // With nothing held it replaces, and with no target yet it moves.
            once.Invoke(null, new object?[] { temp, target, null, false });
            Assert.Equal("new", File.ReadAllText(target));
            var fresh = Path.Combine(_root, "fresh.json");
            File.WriteAllText(fresh + ".tmp", "first");
            once.Invoke(null, new object?[] { fresh + ".tmp", fresh, null, false });
            Assert.Equal("first", File.ReadAllText(fresh));
        }

        /// <summary>Round A3-5 (row A3-5-L1): the one-attempt RENAME does NOT retry, so a caller that keeps its own
        /// retry loop (the host lease writer) has one level of waiting. A held target fails at once, with both files as
        /// they were. With nothing held it renames over the target, and with no target yet it moves. RED at 19923032 by
        /// assertion: the method is not declared there.</summary>
        [Fact]
        public void MoveOverTargetOnce_does_not_retry_a_held_target()
        {
            var once = Mover("MoveOverTargetOnce");
            var (target, temp) = OldTargetAndNewTemp("move-once.json");

            Exception? thrown;
            long elapsed;
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var clock = Stopwatch.StartNew();
                thrown = Record.Exception(() => once.Invoke(null, new object?[] { temp, target }));
                elapsed = clock.ElapsedMilliseconds;
            }

            Assert.IsType<TargetInvocationException>(thrown);
            Assert.True(elapsed < 1000, $"one attempt, no 1,575 ms of retries (took {elapsed} ms)");
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Equal("new", File.ReadAllText(temp));

            // With nothing held it renames over the target, and with no target yet it moves.
            once.Invoke(null, new object?[] { temp, target });
            Assert.Equal("new", File.ReadAllText(target));
            Assert.False(File.Exists(temp), "the rename left the temp file behind");
            var fresh = Path.Combine(_root, "move-fresh.json");
            File.WriteAllText(fresh + ".tmp", "first");
            once.Invoke(null, new object?[] { fresh + ".tmp", fresh });
            Assert.Equal("first", File.ReadAllText(fresh));
        }

        /// <summary>K12, S3-14: an overwriting copy is a replace of its target, so it gets the same retry. The source
        /// stays.</summary>
        [Fact]
        public void CopyOverTarget_over_a_target_held_for_a_moment_copies_once_the_handle_closes_and_keeps_the_source()
        {
            var copy = Mover("CopyOverTarget");
            var (target, source) = OldTargetAndNewTemp("copied.json");

            var handle = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);
            var release = ReleaseLater(handle, 400);
            copy.Invoke(null, new object[] { source, target });
            release.Join();

            Assert.Equal("new", File.ReadAllText(target));
            Assert.Equal("new", File.ReadAllText(source));
        }
    }
}
