/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (A1-G10, lane antigravity-waves-1-7-land; ruled 2026-12-01): <b>a setting that was not saved is not
    /// kept in memory either.</b> When a save does not write (the file is read-only: WriteFailed; the file exists and
    /// did not load: RefusedStoreUnreadable), every setter of <see cref="UserSettingsService"/> and
    /// <c>ResetToDefaults</c> puts the previous value back and raises no change event; when the save is written, the
    /// new value stays. The shared thing is <c>UserSettingsService.SaveOrRestore</c>.
    ///
    /// <para><b>HOW THE SET IS FOUND: BY REFLECTION, with no pinned count.</b> <see cref="Mutators"/> is every public
    /// instance method the class declares that returns void or <see cref="StoreWriteOutcome"/>, except the two save
    /// methods themselves. Each is invoked with two sets of arguments built from its parameter types, chosen so the
    /// two store different values (so at least one differs from what is there). A parameter type this test cannot
    /// build an argument for FAILS the test: teach <see cref="Argument"/>.</para>
    ///
    /// <para><b>WHAT IT CANNOT SEE.</b> It compares the public settings object as JSON, so a value a mutator keeps
    /// somewhere else is not compared; and a mutator that changes nothing with both argument sets is not proved at
    /// all, so it is reported as a failure unless <see cref="ChangesNothingHere"/> says why. Every file is made under
    /// this test's own temp folder.</para>
    /// </summary>
    public sealed class UserSettingsRollbackTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-settings-rollback-" + Guid.NewGuid().ToString("N"));
        private readonly ITestOutputHelper _out;

        public UserSettingsRollbackTests(ITestOutputHelper output)
        {
            _out = output;
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try
            {
                if (!Directory.Exists(_root)) return;
                foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_root, recursive: true);
            }
            catch { /* test cleanup */ }
        }

        private const string NotJson = "{ this is not json";

        private string NewPath(string tag)
        {
            var dir = Path.Combine(_root, tag + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "user-settings.json");
        }

        /// <summary>A service over a settings file that exists and loaded, holding one value that is not a default
        /// (so a reset has something to change).</summary>
        private UserSettingsService Loaded(out string path)
        {
            path = NewPath("loaded");
            var svc = new UserSettingsService(path);
            svc.SetRefreshInterval(42);
            Assert.True(File.Exists(path), "the first save wrote the settings file");
            Assert.Equal(42, svc.GetRefreshInterval());
            return svc;
        }

        /// <summary>A service over a settings file that exists and did not load: every save is refused.</summary>
        private UserSettingsService Damaged(out string path)
        {
            path = NewPath("damaged");
            File.WriteAllText(path, NotJson);
            var svc = new UserSettingsService(path);
            Assert.True(svc.IsStoreDamaged);
            return svc;
        }

        private static string State(UserSettingsService svc) => JsonSerializer.Serialize(svc.GetSettings());

        /// <summary>Every public mutator the class declares: void or StoreWriteOutcome, not a save method.</summary>
        internal static List<MethodInfo> Mutators() =>
            typeof(UserSettingsService).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName)
                .Where(m => m.ReturnType == typeof(void) || m.ReturnType == typeof(StoreWriteOutcome))
                .Where(m => m.Name != "SaveSettings" && m.Name != "SaveSettingsChecked" && m.Name != "Dispose")
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .ToList();

        /// <summary>One argument for a parameter. The two variants store DIFFERENT values through every clamp the
        /// setters apply (1..10, 1..16, 1..30, 2..50, 10..300, 500..10000; 1.0..5.0, 50..1000, 0..10000).</summary>
        private static bool Argument(MethodInfo method, ParameterInfo parameter, int variant, out object? value)
        {
            var type = parameter.ParameterType;
            value = null;
            if (type == typeof(bool)) value = variant == 0;
            else if (type == typeof(int)) value = variant == 0 ? 3 : 600;
            else if (type == typeof(double)) value = variant == 0 ? 2.5 : 700.0;
            else if (type == typeof(DateTime)) value = new DateTime(2020 + variant, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            else if (type == typeof(IEnumerable<string>)) value = new[] { "rollback-id-" + variant };
            else if (type == typeof(string))
                value = method.Name == "SetAppLogoId"
                    ? AppLogoCatalog.All[variant == 0 ? AppLogoCatalog.All.Count - 1 : 0].Id   // an unknown id is stored as "standard"
                    : "rollback-" + (variant == 0 ? "a" : "b");
            else return false;
            return true;
        }

        private static object?[]? Arguments(MethodInfo method, int variant)
        {
            var parameters = method.GetParameters();
            var args = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
                if (!Argument(method, parameters[i], variant, out args[i])) return null;
            return args;
        }

        /// <summary>Mutators that store nothing with this test's arguments in THIS build, with the reason.</summary>
        private static string? ChangesNothingHere(string mutator) =>
            BuildModules.Community && mutator is "SetNoPantsMode" or "SetExperimentalMode"
                ? "compiled out of the community build: the setter returns before it stores anything"
                : null;

        private static bool IsAFailure(StoreWriteOutcome outcome) =>
            outcome == StoreWriteOutcome.WriteFailed || outcome == StoreWriteOutcome.RefusedStoreUnreadable;

        /// <summary>
        /// Drives every mutator with both argument sets over a store in the given state and returns what is wrong.
        /// <paramref name="expectKept"/>: the save is written, so the value must stay (and at least one argument set
        /// must change something); else the save fails, so the settings object must be what it was.
        /// </summary>
        private List<string> Drive(Func<string, (UserSettingsService Service, Action Release)> arrange, bool expectKept, StoreWriteOutcome expected)
        {
            var problems = new List<string>();
            var mutators = Mutators();
            Assert.Contains(mutators, m => m.Name == "SetRefreshInterval");        // liveness: a void setter,
            Assert.Contains(mutators, m => m.Name == "SetUpdateProxyUrl");         // an outcome-returning one,
            Assert.Contains(mutators, m => m.Name == "ResetToDefaults");           // and the reset are all driven
            Assert.Contains(mutators, m => m.Name == "SaveRoadmapSchedule");

            foreach (var mutator in mutators)
            {
                var changed = false;
                for (var variant = 0; variant < 2; variant++)
                {
                    var args = Arguments(mutator, variant);
                    if (args == null)
                    {
                        problems.Add($"{mutator.Name}: this test cannot build an argument for one of its parameters ({string.Join(", ", mutator.GetParameters().Select(p => p.ParameterType.Name))}). Teach Argument.");
                        break;
                    }

                    var (svc, release) = arrange(mutator.Name);
                    var before = State(svc);
                    object? result;
                    try { result = mutator.Invoke(svc, args); }
                    finally { release(); }
                    var after = State(svc);

                    if (after != before) changed = true;
                    if (!expectKept && after != before)
                        problems.Add($"{mutator.Name} (arguments {variant}): the save did not write, and the settings in memory still hold the new value");
                    if (result is StoreWriteOutcome outcome && outcome != expected && outcome != StoreWriteOutcome.NothingToWrite)
                        problems.Add($"{mutator.Name} (arguments {variant}): returned {outcome}, expected {expected}");
                    if (result is StoreWriteOutcome failed && IsAFailure(failed) != !expectKept && failed != StoreWriteOutcome.NothingToWrite)
                        problems.Add($"{mutator.Name} (arguments {variant}): the outcome {failed} does not match a save that {(expectKept ? "was written" : "failed")}");
                }

                if (expectKept && !changed)
                {
                    var why = ChangesNothingHere(mutator.Name);
                    if (why == null)
                        problems.Add($"{mutator.Name}: neither argument set changed a setting after a written save, so this test proves nothing about it. Give Argument a value it stores, or a reason in ChangesNothingHere.");
                    else _out.WriteLine($"changes nothing here: {mutator.Name} ({why})");
                }
            }

            _out.WriteLine($"mutators driven: {mutators.Count}");
            return problems;
        }

        /// <summary>Row "writable -> the new value is kept".</summary>
        [Fact]
        public void Every_mutator_keeps_its_new_value_when_the_save_is_written()
        {
            var problems = Drive(name => (Loaded(out _), () => { }), expectKept: true, StoreWriteOutcome.Saved);
            Assert.True(problems.Count == 0, "settings kept after a written save (A1-G10):\n" + string.Join("\n", problems));
        }

        /// <summary>Row "WriteFailed -> the previous value is restored": the settings file is read-only.</summary>
        [Fact]
        public void Every_mutator_restores_the_previous_value_when_the_write_fails()
        {
            var problems = Drive(_ =>
            {
                var svc = Loaded(out var path);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                return (svc, () => File.SetAttributes(path, FileAttributes.Normal));
            }, expectKept: false, StoreWriteOutcome.WriteFailed);
            Assert.True(problems.Count == 0, "settings rolled back after a failed write (A1-G10):\n" + string.Join("\n", problems));
        }

        /// <summary>Row "Refused -> the previous value is restored": the settings file exists and did not load.</summary>
        [Fact]
        public void Every_mutator_restores_the_previous_value_when_the_save_is_refused()
        {
            string? damagedPath = null;
            var problems = Drive(_ =>
            {
                var svc = Damaged(out var path);
                damagedPath = path;
                return (svc, () => { });
            }, expectKept: false, StoreWriteOutcome.RefusedStoreUnreadable);
            Assert.True(problems.Count == 0, "settings rolled back after a refused save (A1-G10):\n" + string.Join("\n", problems));
            Assert.Equal(NotJson, File.ReadAllText(damagedPath!));
        }

        /// <summary>The three rows through the getters a page reads, with the change event: a failed save reports the
        /// previous value and tells no listener; a written one reports the new value and tells them once.</summary>
        [Fact]
        public void A_failed_save_reports_the_previous_value_through_the_getters_and_raises_no_change_event()
        {
            var svc = Loaded(out var path);
            svc.SetZoomLevel(110);
            Assert.Equal(StoreWriteOutcome.Saved, svc.SetUpdateProxyUrl("http://proxy.example:8080"));
            var zooms = new List<int>();
            svc.OnZoomChanged += zooms.Add;

            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                svc.SetZoomLevel(150);
                Assert.Equal(110, svc.GetZoomLevel());
                Assert.Empty(zooms);

                Assert.Equal(StoreWriteOutcome.WriteFailed, svc.SetUpdateProxyUrl("http://other.example:8080"));
                Assert.Equal("http://proxy.example:8080", svc.GetUpdateProxyUrl());

                Assert.Equal(StoreWriteOutcome.WriteFailed, svc.ResetToDefaults());
                Assert.Equal(42, svc.GetRefreshInterval());
                Assert.Equal(110, svc.GetZoomLevel());
                Assert.Equal("http://proxy.example:8080", svc.GetUpdateProxyUrl());
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }

            svc.SetZoomLevel(150);
            Assert.Equal(150, svc.GetZoomLevel());
            Assert.Equal(new[] { 150 }, zooms);

            Assert.Equal(StoreWriteOutcome.Saved, svc.ResetToDefaults());
            Assert.NotEqual(42, svc.GetRefreshInterval());
            Assert.Null(svc.GetUpdateProxyUrl());

            var refused = Damaged(out _);
            var before = refused.GetZoomLevel();
            refused.OnZoomChanged += zooms.Add;
            refused.SetZoomLevel(before + 25);
            Assert.Equal(before, refused.GetZoomLevel());
            Assert.Equal(StoreWriteOutcome.RefusedStoreUnreadable, refused.SetUpdateProxyUrl("http://proxy.example:8080"));
            Assert.Null(refused.GetUpdateProxyUrl());
            Assert.Equal(new[] { 150 }, zooms);
        }
    }
}
