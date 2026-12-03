/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using FluentAssertions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// <see cref="ConfigFileHelper.Save{T}"/> survives a TRANSIENT open handle on its target, and still fails on a
    /// lasting one (package bundle-test-and-landing-reliability, member portal-settings-tests-share-one-file).
    ///
    /// <para>The landing suite failed one PortalStoreWriteGuardTests test on 2026-10-15 (WriteFailed) and another on
    /// 2026-11-11 (UnauthorizedAccessException at the replace-move in Save), each in a SERIAL test host whose shard
    /// had its own bin copy, so no second test wrote the file. Measured 2026-11-12: any other handle on the target,
    /// even one sharing read, write and delete (a scanner's shape), makes the replace-move fail with Win32 error 5,
    /// and the move succeeds once the handle closes. These tests hold that handle for real and measure the disk.</para>
    /// </summary>
    public class ConfigFileHelperTransientHandleTests : IDisposable
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), "sqlt-transient-handle-" + Guid.NewGuid().ToString("N"));

        public ConfigFileHelperTransientHandleTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class Shape
        {
            public string Value { get; set; } = "";
        }

        private string Target()
        {
            var target = Path.Combine(_root, "settings.json");
            ConfigFileHelper.Save(target, new Shape { Value = "old" });
            return target;
        }

        /// <summary>How long a "for a moment" holder keeps its handle: inside the 1,575 ms retry window.</summary>
        private const int HoldMs = 400;

        /// <summary>
        /// Runs <paramref name="act"/> at once, on this thread, while <paramref name="handle"/> is held; the handle closes
        /// <see cref="HoldMs"/> later. Measured 2026-11-12 (window 259, mutant iox-sharing-not-transient): with a 150 ms
        /// hold released by Task.Run and the act behind a FluentAssertions call, a cold test host's JIT ran past the
        /// release, the first move met no handle, and the mutant stayed green. Here the act starts before any wait and
        /// no assertion runs until it returns, so a pass with elapsed &gt;= <see cref="MinWaitMs"/> proves the move waited.
        /// The release runs on its own thread, not the thread pool, so a stalled pool cannot hold the handle past the
        /// 1,575 ms of retries; and the sleep's coarse system timer can end up to one tick (about 15.6 ms) before the
        /// stopwatch reads HoldMs, hence the 20 ms allowance (re-gate finding N1, 2026-11-12).
        /// </summary>
        private static (Exception? Thrown, long ElapsedMs) TimedWhileHeld(FileStream handle, Action act)
        {
            var clock = Stopwatch.StartNew();
            var release = new Thread(() => { Thread.Sleep(HoldMs); handle.Dispose(); }) { IsBackground = true };
            release.Start();
            Exception? thrown = null;
            try { act(); } catch (Exception ex) { thrown = ex; }
            var elapsed = clock.ElapsedMilliseconds;
            if (!release.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException("the held handle was never released");
            return (thrown, elapsed);
        }

        /// <summary>The least a move that met the held handle can have waited: HoldMs less one coarse timer tick.</summary>
        private const int MinWaitMs = HoldMs - 20;

        /// <summary>The scanner's handle: read access, sharing everything.</summary>
        private static FileStream HoldLikeAScanner(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        [Fact]
        public void A_save_over_a_target_held_open_for_a_moment_succeeds_once_the_handle_closes()
        {
            var target = Target();   // also JITs Save, so the first move attempt runs while the handle is held
            var handle = HoldLikeAScanner(target);
            var (thrown, elapsed) = TimedWhileHeld(handle, () => ConfigFileHelper.Save(target, new Shape { Value = "new" }));

            thrown.Should().BeNull("a handle that closes within the retry window is not a reason to lose the save");
            elapsed.Should().BeGreaterThanOrEqualTo(MinWaitMs, "the first move met the held target and waited for it");
            ConfigFileHelper.Load<Shape>(target).Value.Should().Be("new");
            File.Exists(target + ".tmp").Should().BeFalse("the temp file is consumed by the move");
        }

        [Fact]
        public void A_save_over_a_target_held_open_throughout_still_fails_and_leaves_no_temp_file()
        {
            var target = Target();
            var before = File.ReadAllBytes(target);
            using (HoldLikeAScanner(target))
            {
                var save = () => ConfigFileHelper.Save(target, new Shape { Value = "new" });
                save.Should().Throw<UnauthorizedAccessException>("a denial that outlasts the retries is still reported");
            }
            File.ReadAllBytes(target).Should().Equal(before, "a failed save leaves the old file as it was");
            File.Exists(target + ".tmp").Should().BeFalse("the failure path discards the temp file");
        }

        [Fact]
        public void A_failure_no_wait_can_fix_is_not_retried()
        {
            var missingTemp = Path.Combine(_root, "never-written.tmp");
            var target = Path.Combine(_root, "settings.json");
            var clock = Stopwatch.StartNew();

            var move = () => ConfigFileHelper.MoveOverTarget(missingTemp, target);

            move.Should().Throw<FileNotFoundException>();
            var allRetries = 0;
            foreach (var d in ConfigFileHelper.MoveRetryDelaysMs) allRetries += d;
            clock.ElapsedMilliseconds.Should().BeLessThan(allRetries,
                "a missing source is not a held target: waiting out the retries would only delay the same failure");
        }

        [Fact]
        public void A_move_whose_temp_file_is_held_for_a_moment_succeeds_once_the_handle_closes()
        {
            // Gate finding F5 (2026-11-12): a holder of the just-written TEMP file that does not share delete (a scanner
            // reading what was just written) makes the move fail with Win32 32, an IOException sharing violation, not
            // the target's Win32 5. It is a transient handle too, and the move succeeds once it closes.
            var target = Target();
            var temp = Path.Combine(_root, "settings.json.tmp");
            var warm = Path.Combine(_root, "warm.json");
            File.WriteAllText(warm + ".tmp", "{}");
            ConfigFileHelper.MoveOverTarget(warm + ".tmp", warm);   // JIT the mover before the timed part
            File.WriteAllText(temp, "{\"Value\":\"new\"}");
            var handle = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read);
            var (thrown, elapsed) = TimedWhileHeld(handle, () => ConfigFileHelper.MoveOverTarget(temp, target));

            thrown.Should().BeNull("a sharing violation on the temp file is a transient handle too");
            elapsed.Should().BeGreaterThanOrEqualTo(MinWaitMs, "the first move met the held temp file and waited for it");
            ConfigFileHelper.Load<Shape>(target).Value.Should().Be("new");
        }

        [Fact]
        public void A_read_only_target_is_not_retried()
        {
            // Shape row 15 (meta queue/bundle-test-and-landing-reliability.md): a read-only target denies the
            // replace-move with the same UnauthorizedAccessException a held handle does, but no wait can fix it, and
            // the wait would run inside the caller's store lock on every save. It throws at once, file unchanged.
            var target = Path.Combine(_root, "settings.json");
            var temp = Path.Combine(_root, "settings.json.tmp");
            File.WriteAllText(target, "{\"Value\":\"old\"}");
            File.WriteAllText(temp, "{\"Value\":\"new\"}");
            File.SetAttributes(target, FileAttributes.ReadOnly);
            try
            {
                var clock = Stopwatch.StartNew();

                var move = () => ConfigFileHelper.MoveOverTarget(temp, target);

                move.Should().Throw<UnauthorizedAccessException>();
                clock.ElapsedMilliseconds.Should().BeLessThan(ConfigFileHelper.MoveRetryDelaysMs[0] * 8,
                    "a read-only target is a lasting denial: retrying would stall every save for the full 1,575 ms");
                File.ReadAllText(target).Should().Be("{\"Value\":\"old\"}");
            }
            finally
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }
        }

        [Fact]
        public void ReplaceOverTarget_over_a_target_held_open_for_a_moment_succeeds_and_writes_prior_copy()
        {
            var target = Path.Combine(_root, "ledger.json");
            var backup = target + ".bak";
            var warm = Path.Combine(_root, "warm-replace.json");
            File.WriteAllText(warm, "{\"Value\":\"warm-old\"}");
            File.WriteAllText(warm + ".tmp", "{\"Value\":\"warm-new\"}");
            ConfigFileHelper.ReplaceOverTarget(warm + ".tmp", warm, warm + ".bak", ignoreMetadataErrors: true);

            File.WriteAllText(target, "{\"Value\":\"old\"}");
            var temp = target + ".tmp";
            File.WriteAllText(temp, "{\"Value\":\"new\"}");

            // File.Replace (ReplaceFileW) blocks with ERROR_SHARING_VIOLATION (32) against an open handle without FileShare.Delete.
            var handle = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            var (thrown, elapsed) = TimedWhileHeld(handle, () =>
                ConfigFileHelper.ReplaceOverTarget(temp, target, backup, ignoreMetadataErrors: true));

            thrown.Should().BeNull("a handle that closes within the retry window must not fail ReplaceOverTarget");
            elapsed.Should().BeGreaterThanOrEqualTo(MinWaitMs, "ReplaceOverTarget met the held target and waited for it");
            File.ReadAllText(target).Should().Be("{\"Value\":\"new\"}");
            File.ReadAllText(backup).Should().Be("{\"Value\":\"old\"}");
            File.Exists(temp).Should().BeFalse("the temp file is consumed by File.Replace");
        }

        [Fact]
        public void ReplaceOverTarget_read_only_target_and_missing_target_and_missing_temp_behave_as_expected()
        {
            var roTarget = Path.Combine(_root, "ro.json");
            var roTemp = roTarget + ".tmp";
            File.WriteAllText(roTarget, "old");
            File.WriteAllText(roTemp, "new");
            File.SetAttributes(roTarget, FileAttributes.ReadOnly);
            try
            {
                var clock = Stopwatch.StartNew();
                var act = () => ConfigFileHelper.ReplaceOverTarget(roTemp, roTarget, null);
                act.Should().Throw<UnauthorizedAccessException>();
                clock.ElapsedMilliseconds.Should().BeLessThan(ConfigFileHelper.MoveRetryDelaysMs[0] * 8,
                    "a read-only target is a lasting denial and must not stall inside the retry loop");
            }
            finally
            {
                File.SetAttributes(roTarget, FileAttributes.Normal);
            }

            var newTarget = Path.Combine(_root, "initial.json");
            var newTemp = newTarget + ".tmp";
            File.WriteAllText(newTemp, "first");
            ConfigFileHelper.ReplaceOverTarget(newTemp, newTarget, newTarget + ".bak", ignoreMetadataErrors: true);
            File.ReadAllText(newTarget).Should().Be("first");

            var missingTemp = Path.Combine(_root, "absent.tmp");
            var missingAct = () => ConfigFileHelper.ReplaceOverTarget(missingTemp, newTarget, null);
            missingAct.Should().Throw<FileNotFoundException>();
        }

        [Fact]
        public void MoveOverTarget_without_overwrite_refuses_to_clobber_existing_target_without_retrying()
        {
            var target = Target();
            var temp = Path.Combine(_root, "export.tmp");
            File.WriteAllText(temp, "{\"Value\":\"export\"}");

            var clock = Stopwatch.StartNew();
            var act = () => ConfigFileHelper.MoveOverTarget(temp, target, overwrite: false);

            act.Should().Throw<IOException>();
            clock.ElapsedMilliseconds.Should().BeLessThan(ConfigFileHelper.MoveRetryDelaysMs[0] * 8);
            ConfigFileHelper.Load<Shape>(target).Value.Should().Be("old");
        }
    }
}
