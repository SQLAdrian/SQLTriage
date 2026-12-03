/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Sdk;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant I2 (lane alt-logo-swap): the shortcut rewriter can only change an icon it owns.
    /// Real <c>.lnk</c> files in a temp dir, made with the same COM interop the rewriter uses:
    /// <list type="bullet">
    /// <item>A targets <c>X.exe</c> (the "app"), icon empty: the only one that may change.</item>
    /// <item>B targets <c>Y.exe</c>: another app's shortcut, byte-identical after every run.</item>
    /// <item>C is a <c>.txt</c>: not a shortcut, byte-identical.</item>
    /// <item>D targets <c>X.exe</c> but is read-only: reported as failed, never thrown.</item>
    /// <item>E targets <c>X.exe</c> with the user's own icon <c>C:\foo.ico</c>: skipped-not-ours, byte-identical.</item>
    /// </list>
    /// The specimen control proves the "B is byte-identical" check can fail.
    /// </summary>
    public sealed class ShortcutIconRewriterTests : IDisposable
    {
        private readonly string _root;
        private readonly string _app;
        private readonly string _exe;
        private readonly string _otherExe;
        private readonly string _owned;
        private readonly string _d20;
        private readonly string _links;
        private string A => Path.Combine(_links, "A.lnk");
        private string B => Path.Combine(_links, "B.lnk");
        private string C => Path.Combine(_links, "C.txt");
        private string D => Path.Combine(_links, "D.lnk");
        private string E => Path.Combine(_links, "E.lnk");
        private int _notified;

        public ShortcutIconRewriterTests()
        {
            _root = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), "lnk-rewrite-" + Guid.NewGuid().ToString("N"))).FullName;
            _app = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
            _exe = Path.Combine(_app, "X.exe");
            _otherExe = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "other")).FullName, "Y.exe");
            _owned = Directory.CreateDirectory(Path.Combine(_app, "wwwroot", "images", "logos")).FullName;
            _d20 = Path.Combine(_owned, "d20.ico");
            _links = Directory.CreateDirectory(Path.Combine(_root, "links")).FullName;
            File.WriteAllText(_exe, "dummy");
            File.WriteAllText(_otherExe, "dummy");
            File.WriteAllText(_d20, "dummy");

            ShellLinkInterop.Create(A, _exe, "--flag value", _app, null, 0);
            ShellLinkInterop.Create(B, _otherExe, null, null, null, 0);
            File.WriteAllText(C, "not a shortcut");
            ShellLinkInterop.Create(D, _exe, null, null, null, 0);
            File.SetAttributes(D, File.GetAttributes(D) | FileAttributes.ReadOnly);
            ShellLinkInterop.Create(E, _exe, null, null, @"C:\foo.ico", 0);
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_root, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private ShortcutIconRewriter Rewriter(Func<string?, string, bool>? matcher = null) =>
            new(matcher, () => _notified++);

        private ShortcutIconReport Run(string? iconPath, Func<string?, string, bool>? matcher = null) =>
            Rewriter(matcher).Rewrite(_exe, iconPath, _owned, new[] { new ShortcutRoot(_links, false, false) });

        private static void AssertUntouched(byte[] before, string path, string label) =>
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(path)),
                label + " (" + Path.GetFileName(path) + ") was rewritten; it is not this app's to change.");

        private static bool SamePath(string? a, string b) =>
            string.Equals(Path.GetFullPath(a!), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        [Fact]
        public void Only_the_owned_shortcut_to_this_exe_changes_and_only_its_icon()
        {
            var aBefore = ShellLinkInterop.Read(A);
            var b = File.ReadAllBytes(B);
            var c = File.ReadAllBytes(C);
            var e = File.ReadAllBytes(E);

            var report = Run(_d20);

            Assert.Equal(new[] { A }, report.Changed);
            var aAfter = ShellLinkInterop.Read(A);
            Assert.True(SamePath(aAfter.Target, _exe), "A's target moved: " + aAfter.Target);
            Assert.Equal(aBefore.Target, aAfter.Target);
            Assert.Equal("--flag value", aAfter.Arguments);
            Assert.Equal(aBefore.Arguments, aAfter.Arguments);
            Assert.Equal(aBefore.WorkingDirectory, aAfter.WorkingDirectory);
            Assert.True(SamePath(aAfter.IconPath, _d20), "A's icon is " + aAfter.IconPath);
            Assert.Equal(0, aAfter.IconIndex);

            AssertUntouched(b, B, "B");
            AssertUntouched(c, C, "C");
            AssertUntouched(e, E, "E");
            Assert.Equal(new[] { E }, report.SkippedNotOurs);

            var d = Assert.Single(report.Failed);
            Assert.Equal(D, d.Path);
            Assert.False(string.IsNullOrWhiteSpace(d.Reason));
            Assert.False(d.NeedsAdministrator);
            Assert.Equal(1, _notified);

            // Idempotent: a second run changes nothing and does not refresh the shell again.
            var again = Run(_d20);
            Assert.Empty(again.Changed);
            Assert.Contains(A, again.AlreadyCorrect);
            Assert.Equal(1, _notified);

            // Round trip to standard: A goes back to (exe, 0) and E is still the user's.
            var back = Run(null);
            Assert.Equal(new[] { A }, back.Changed);
            var aStandard = ShellLinkInterop.Read(A);
            Assert.True(SamePath(aStandard.IconPath, _exe), "A's icon is " + aStandard.IconPath);
            Assert.Equal(0, aStandard.IconIndex);
            AssertUntouched(e, E, "E");
            AssertUntouched(b, B, "B");
        }

        [Fact]
        public void A_fresh_shortcut_with_no_icon_is_already_standard_and_is_not_written()
        {
            var fresh = Path.Combine(_links, "Fresh.lnk");
            ShellLinkInterop.Create(fresh, _exe, null, null, null, 0);
            var before = File.ReadAllBytes(fresh);
            var aBefore = File.ReadAllBytes(A);

            var report = Run(null);

            Assert.Empty(report.Changed);
            Assert.Contains(fresh, report.AlreadyCorrect);
            Assert.Contains(A, report.AlreadyCorrect);
            AssertUntouched(before, fresh, "a fresh standard shortcut");
            AssertUntouched(aBefore, A, "A (already standard)");
            Assert.Equal(0, _notified);
        }

        [Fact]
        public void An_environment_variable_target_is_expanded_before_matching()
        {
            Environment.SetEnvironmentVariable("SQLT_LNK_TEST_ROOT", _app);
            try
            {
                Assert.True(ShortcutIconRewriter.TargetIsExe(@"%SQLT_LNK_TEST_ROOT%\X.exe", Path.GetFullPath(_exe)));
                Assert.False(ShortcutIconRewriter.TargetIsExe(@"%SQLT_LNK_TEST_ROOT%\Y.exe", Path.GetFullPath(_exe)));
            }
            finally
            {
                Environment.SetEnvironmentVariable("SQLT_LNK_TEST_ROOT", null);
            }
        }

        /// <summary>
        /// SPECIMEN CONTROL. A matcher that ignores the target (the defect I2 exists to prevent)
        /// must make the SAME "B is byte-identical" assertion the main test uses go red. If this
        /// passed with B untouched, that assertion could not detect a rewrite and would be decoration.
        /// </summary>
        [Fact]
        public void Specimen_a_matcher_that_ignores_the_target_turns_the_B_assertion_red()
        {
            var b = File.ReadAllBytes(B);

            var report = Run(_d20, matcher: (_, _) => true);

            Assert.Contains(B, report.Changed);
            var red = Record.Exception(() => AssertUntouched(b, B, "B"));
            Assert.IsAssignableFrom<XunitException>(red);
        }

        [Fact]
        public void A_browser_hosted_container_changes_no_shortcut_and_does_not_scan()
        {
            var settings = new UserSettingsService(Path.Combine(_root, "user-settings.json"));
            settings.SetAppLogoId("d20");
            var service = new ShortcutIconService(HostEnvironmentInfo.BrowserHosted, settings);

            var report = service.ApplyCurrent();

            Assert.NotNull(report.NotApplicableReason);
            Assert.Empty(report.Changed);
            Assert.Empty(report.AlreadyCorrect);
            Assert.Empty(report.Failed);
            Assert.Equal(report.NotApplicableReason, report.Summary());
        }

        [Fact]
        public void The_summary_is_one_plain_line()
        {
            var r = new ShortcutIconReport();
            r.Changed.Add("a"); r.Changed.Add("b");
            r.Failed.Add(new ShortcutIconFailure("c", "denied", true));
            Assert.Equal("Updated 2 shortcuts. 1 all-users shortcut needs an administrator.", r.Summary());
            Assert.Equal("No shortcuts point at this copy of SQLTriage.", new ShortcutIconReport().Summary());
        }
    }
}
