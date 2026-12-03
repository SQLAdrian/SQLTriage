/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Brief section 9d F2 (lane signin-onboarding-followups, fix round 1). INVARIANT: a Settings action
    /// on one field changes only that field of the STORED record. A Settings row is a copy the page
    /// loaded earlier and may be stale; before this round the role, enable and "mark reviewed" handlers
    /// handed that row to <see cref="RbacService.UpdateUser"/>, which replaces the whole record, so a
    /// password set or a SID bound since the page loaded was wiped and the audit log blamed the admin.
    ///
    /// <para>Each fact DRIVES THE SETTINGS HANDLER (a <c>SQLTriage.Pages.Settings</c> instance whose
    /// injected services are set by reflection, as CredentialRefusalSurfaceTests does) with a row taken
    /// before the interleaved write. Ported from the gate's probes G1a, G1b, G1c and the verifier's P1a,
    /// P1b, which drove the same shape through the service. The failure-path facts drive the three
    /// one-field writes (<see cref="RbacService.ChangeUserRole"/>, <see cref="RbacService.SetUserEnabled"/>,
    /// <see cref="RbacService.MarkUserReviewed"/>) directly.</para>
    /// </summary>
    public sealed class RbacSettingsStaleRowTests : IDisposable
    {
        private const string Pw = "stale-row-specimen-pw-1";   // a test specimen, not a credential

        private readonly string _dir;
        private readonly string _configPath;
        private readonly string _usersPath;
        private readonly ITestOutputHelper _out;
        private readonly List<AuditLogService> _audits = new();

        public RbacSettingsStaleRowTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "rbac-stale-row-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _configPath = Path.Combine(_dir, "rbac-config.json");
            _usersPath = Path.Combine(_dir, "rbac-users.json");
        }

        public void Dispose()
        {
            foreach (var a in _audits) { try { a.Dispose(); } catch { /* test cleanup */ } }
            try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
        }

        // ── Through the Settings handlers ─────────────────────────────────────────────────────

        /// <summary>G1a: tab 1 loaded carol's row; tab 2 set her first password; tab 1 then changes her role.</summary>
        [Fact]
        public void G1a_StaleRow_RoleChange_AfterAPasswordWasSet_KeepsTheHash()
        {
            var cfg = new RbacConfig { Enabled = true };
            cfg.LocalPassword.Enabled = true;
            var (rbac, audit) = Build(cfg,
                new RbacUser { Id = "u-a", Email = "a@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin, PasswordHash = RbacService.HashPassword(Pw) },
                new RbacUser { Id = "u-c", Email = "carol@example.com", Provider = AuthProviders.Local, Role = AppRoles.Viewer });
            var tab1 = SettingsPage(rbac, audit);

            Assert.Equal(StoreWriteOutcome.Saved, rbac.SetInitialLocalPassword("u-c", Pw, "tab2-admin"));
            Invoke(tab1, "ChangeUserRole", Row(tab1, "u-c"), AppRoles.Operator);

            var inMemory = rbac.GetUsers().Single(u => u.Id == "u-c");
            var onDisk = Restarted().GetUsers().Single(u => u.Id == "u-c");
            _out.WriteLine($"G1a memory: role={inMemory.Role} hash={Has(inMemory.PasswordHash)} | disk: role={onDisk.Role} hash={Has(onDisk.PasswordHash)}");
            Dump(audit, "G1a");

            Assert.Equal(AppRoles.Operator, inMemory.Role);   // the handler did write (non-vacuity)
            Assert.Equal(AppRoles.Operator, onDisk.Role);
            Assert.False(string.IsNullOrEmpty(inMemory.PasswordHash), "the role change wiped the hash in memory");
            Assert.False(string.IsNullOrEmpty(onDisk.PasswordHash), "the role change wiped the hash on disk");
            Assert.NotNull(rbac.ValidateLocalLogin("carol@example.com", Pw));
            Assert.NotNull(Restarted().ValidateLocalLogin("carol@example.com", Pw));
            Assert.DoesNotContain(Entries(audit), e => e.Details["Field"] == "Password" && e.Details["NewValue"] == "(none)");
        }

        /// <summary>P1b: the same interleaving; the audit trail reads exactly "Password set, then Role changed".</summary>
        [Fact]
        public void P1b_StaleRow_RoleChange_AuditNamesOnlyThePasswordSetAndTheRole()
        {
            var cfg = new RbacConfig { Enabled = true };
            cfg.LocalPassword.Enabled = true;
            var (rbac, audit) = Build(cfg,
                new RbacUser { Id = "u-a", Email = "a@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin, PasswordHash = RbacService.HashPassword(Pw) },
                new RbacUser { Id = "u-c", Email = "carol@example.com", Provider = AuthProviders.Local, Role = AppRoles.Viewer });
            var tab1 = SettingsPage(rbac, audit);

            Assert.Equal(StoreWriteOutcome.Saved, rbac.SetInitialLocalPassword("u-c", Pw, "tab 2"));
            Assert.NotNull(rbac.ValidateLocalLogin("carol@example.com", Pw));
            Invoke(tab1, "ChangeUserRole", Row(tab1, "u-c"), AppRoles.Operator);
            Dump(audit, "P1b");

            var entries = Entries(audit);
            Assert.Equal(new[] { "Password:(none)->(set)", "Role:viewer->operator" },
                entries.Select(e => e.Details["Field"] + ":" + e.Details["OldValue"] + "->" + e.Details["NewValue"]).ToArray());
            Assert.Equal("tab 2", entries[0].Details["UpdatedBy"]);
            Assert.Equal(Environment.UserName, entries[1].Details["UpdatedBy"]);   // the desktop page's AuditActor
            Assert.NotNull(rbac.ValidateLocalLogin("carol@example.com", Pw));
        }

        /// <summary>G1b: the page loaded bob's row; his first Windows sign-in binds his SID; the admin then disables him from the stale row.</summary>
        [Fact]
        public void G1b_StaleRow_Toggle_AfterFirstWindowsSignIn_KeepsTheSid()
        {
            var cfg = new RbacConfig { Enabled = true };
            cfg.Windows.Enabled = true;
            var (rbac, audit) = Build(cfg,
                new RbacUser { Id = "u-admin", Email = @"CONTOSO\admin", Provider = AuthProviders.Windows, Role = AppRoles.Admin, Sid = "S-1-5-21-9-9-9-500" },
                new RbacUser { Id = "u-bob", Email = @"CONTOSO\bob", Provider = AuthProviders.Windows, Role = AppRoles.Viewer });
            var page = SettingsPage(rbac, audit);

            Assert.NotNull(rbac.RecordLogin(@"CONTOSO\bob", "Bob", AuthProviders.Windows, "S-1-5-21-9-9-9-1001"));
            Invoke(page, "ToggleUserEnabled", Row(page, "u-bob"), false);

            var after = rbac.GetUsers().Single(u => u.Id == "u-bob");
            var onDisk = Restarted().GetUsers().Single(u => u.Id == "u-bob");
            _out.WriteLine($"G1b memory: enabled={after.Enabled} sid={after.Sid ?? "(null)"} | disk: enabled={onDisk.Enabled} sid={onDisk.Sid ?? "(null)"}");
            Dump(audit, "G1b");

            Assert.False(after.Enabled);   // the handler did write (non-vacuity)
            Assert.False(onDisk.Enabled);
            Assert.Equal("S-1-5-21-9-9-9-1001", after.Sid);
            Assert.Equal("S-1-5-21-9-9-9-1001", onDisk.Sid);
            Assert.DoesNotContain(Entries(audit), e => e.Details["Field"] == "Sid");
            var e = Assert.Single(Entries(audit));
            Assert.Equal("Enabled", e.Details["Field"]);
        }

        /// <summary>G1c: the ONLY admin gets a first password (Enforcing); a tab loaded before that marks the admin reviewed.</summary>
        [Fact]
        public void G1c_StaleRow_MarkReviewed_OfTheOnlyAdmin_LeavesThePostureEnforcing()
        {
            var cfg = new RbacConfig { Enabled = true };
            cfg.LocalPassword.Enabled = true;
            var (rbac, audit) = Build(cfg,
                new RbacUser { Id = "u-only", Email = "only.admin@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin });
            var page = SettingsPage(rbac, audit);

            Assert.Equal(StoreWriteOutcome.Saved, rbac.SetInitialLocalPassword("u-only", Pw, "this machine (break-glass), not signed in"));
            Assert.Equal(RbacService.PostureKind.Enforcing, rbac.DescribeEnforcementPosture().Kind);

            Invoke(page, "MarkUserAccessReviewed", Row(page, "u-only"));

            var after = rbac.GetUsers().Single();
            _out.WriteLine($"G1c posture={rbac.DescribeEnforcementPosture().Kind} reviewedAt={after.LastReviewedAt:o} hash={Has(after.PasswordHash)}");
            Dump(audit, "G1c");
            Assert.NotNull(after.LastReviewedAt);   // the handler did write (non-vacuity)
            Assert.Equal(RbacService.PostureKind.Enforcing, rbac.DescribeEnforcementPosture().Kind);
            Assert.Equal(RbacService.PostureKind.Enforcing, Restarted().DescribeEnforcementPosture().Kind);
            Assert.NotNull(rbac.ValidateLocalLogin("only.admin@example.com", Pw));
        }

        /// <summary>P1a: the page loaded bob's row before a sign-in bound his SID; the admin then marks him reviewed.</summary>
        [Fact]
        public void P1a_StaleRow_MarkReviewed_KeepsTheSidASignInBound()
        {
            var cfg = new RbacConfig { Enabled = true };
            cfg.Windows.Enabled = true;
            var (rbac, audit) = Build(cfg,
                new RbacUser { Id = "u-admin", Email = @"CONTOSO\admin", Provider = AuthProviders.Windows, Role = AppRoles.Admin, Sid = "S-1-5-21-1-1-1-500" },
                new RbacUser { Id = "u-bob", Email = @"CONTOSO\bob", Provider = AuthProviders.Windows, Role = AppRoles.Viewer });
            var page = SettingsPage(rbac, audit);

            Assert.NotNull(rbac.RecordLogin(@"CONTOSO\bob", "Bob", AuthProviders.Windows, "S-1-5-21-1-1-1-1001"));
            Invoke(page, "MarkUserAccessReviewed", Row(page, "u-bob"));

            var after = rbac.GetUsers().Single(u => u.Id == "u-bob");
            var onDisk = Restarted().GetUsers().Single(u => u.Id == "u-bob");
            _out.WriteLine($"P1a memory: reviewedAt={after.LastReviewedAt:o} sid={after.Sid ?? "(null)"} | disk sid={onDisk.Sid ?? "(null)"}");
            Dump(audit, "P1a");
            Assert.NotNull(after.LastReviewedAt);   // the handler did write (non-vacuity)
            Assert.Equal("S-1-5-21-1-1-1-1001", after.Sid);
            Assert.Equal("S-1-5-21-1-1-1-1001", onDisk.Sid);
            Assert.Empty(Entries(audit));   // a review writes no UserUpdated entry
        }

        // ── The one-field writes, directly: failure paths and the no-change rule ──────────────

        [Theory]
        [InlineData("role")]
        [InlineData("enabled")]
        [InlineData("reviewed")]
        public void AFailedSave_LeavesTheFieldUnchangedInMemory_AndWritesNoEntry(string which)
        {
            var (rbac, audit) = Build(new RbacConfig(),
                new RbacUser { Id = "u-1", Email = "one@example.com", Provider = AuthProviders.Local, Role = AppRoles.Viewer, Enabled = true });
            // ConfigStoreWriteGuardTests' real fault: the atomic write's temp path is a directory.
            Directory.CreateDirectory(_usersPath + ".tmp");

            var outcome = which switch
            {
                "role" => rbac.ChangeUserRole("u-1", AppRoles.Admin, "test-actor"),
                "enabled" => rbac.SetUserEnabled("u-1", false, "test-actor"),
                _ => rbac.MarkUserReviewed("u-1", DateTime.UtcNow, "reviewer", "test-actor"),
            };

            var after = rbac.GetUsers().Single();
            _out.WriteLine($"{which}: {outcome} role={after.Role} enabled={after.Enabled} reviewedAt={after.LastReviewedAt:o}");
            Assert.Equal(StoreWriteOutcome.WriteFailed, outcome);
            Assert.Equal(AppRoles.Viewer, after.Role);
            Assert.True(after.Enabled);
            Assert.Null(after.LastReviewedAt);
            Assert.Null(after.LastReviewedBy);
            Assert.Empty(Entries(audit));
        }

        [Fact]
        public void AWriteThatChangesNothing_IsSaved_AndWritesNoEntry_AndAnUnknownIdWritesNothing()
        {
            var (rbac, audit) = Build(new RbacConfig(),
                new RbacUser { Id = "u-1", Email = "one@example.com", Provider = AuthProviders.Local, Role = AppRoles.Viewer, Enabled = true });

            Assert.Equal(StoreWriteOutcome.Saved, rbac.ChangeUserRole("u-1", AppRoles.Viewer, "test-actor"));
            Assert.Equal(StoreWriteOutcome.Saved, rbac.SetUserEnabled("u-1", true, "test-actor"));
            Assert.Empty(Entries(audit));

            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.ChangeUserRole("no-such-id", AppRoles.Admin, "test-actor"));
            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.SetUserEnabled("no-such-id", false, "test-actor"));
            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.MarkUserReviewed("no-such-id", DateTime.UtcNow, "r", "test-actor"));
            Assert.Empty(Entries(audit));
        }

        // ── rig ───────────────────────────────────────────────────────────────────────────────

        private (RbacService, AuditLogService) Build(RbacConfig config, params RbacUser[] users)
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
            File.WriteAllText(_usersPath, JsonSerializer.Serialize(users.ToList()));
            var audit = new AuditLogService(Path.Combine(_dir, "audit-" + _audits.Count), startFlushTimer: false);
            _audits.Add(audit);
            return (new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath, audit), audit);
        }

        private RbacService Restarted() => new(NullLogger<RbacService>.Instance, _configPath, _usersPath);

        /// <summary>A desktop-hosted Settings page that has loaded its user rows, as OnInitialized leaves it.</summary>
        private static SQLTriage.Pages.Settings SettingsPage(RbacService rbac, AuditLogService audit)
        {
            var page = new SQLTriage.Pages.Settings();
            Set(page, "RbacService", rbac);
            Set(page, "AuditLog", audit);
            Set(page, "UserState", new AppUserState(HostEnvironmentInfo.Desktop, rbac,
                new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance));
            Set(page, "_rbacUsers", rbac.GetUsers());
            return page;
        }

        /// <summary>The row the page is showing, which is what the markup hands the handler.</summary>
        private static RbacUser Row(object page, string id) =>
            ((List<RbacUser>)Get(page, "_rbacUsers")!).Single(u => u.Id == id);

        private static List<AuditLogEntry> Entries(AuditLogService audit) =>
            RbacAuditCompletenessTests.RbacEntries(audit).Where(e => e.EventType == AuditEventType.UserUpdated).ToList();

        private void Dump(AuditLogService audit, string label)
        {
            foreach (var e in RbacAuditCompletenessTests.RbacEntries(audit))
                _out.WriteLine(label + " AUDIT: " + e.EventType + " | " + string.Join("; ", e.Details.Select(kv => kv.Key + "=" + kv.Value)));
        }

        private static string Has(string? hash) => string.IsNullOrEmpty(hash) ? "(none)" : "(present)";

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static object? Get(object target, string name)
        {
            var t = target.GetType();
            var f = t.GetField(name, Any);
            if (f != null) return f.GetValue(target);
            var p = t.GetProperty(name, Any) ?? throw new MissingMemberException(t.Name, name);
            return p.GetValue(target);
        }

        private static void Set(object target, string name, object? value)
        {
            var t = target.GetType();
            var f = t.GetField(name, Any);
            if (f != null) { f.SetValue(target, value); return; }
            var p = t.GetProperty(name, Any) ?? throw new MissingMemberException(t.Name, name);
            p.SetValue(target, value);
        }

        private static void Invoke(object target, string name, params object[] args)
        {
            var m = target.GetType().GetMethod(name, Any) ?? throw new MissingMethodException(target.GetType().Name, name);
            try { m.Invoke(target, args); }
            catch (TargetInvocationException tie) when (tie.InnerException != null) { throw tie.InnerException; }
        }
    }
}
