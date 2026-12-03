/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I-3 of lane signin-onboarding-followups: every successful write that changes who can sign in,
    /// or how, produces the audit entries this class expects (naming actor, target and change), and a
    /// refused or failed write produces none. The entries are written INSIDE <see cref="RbacService"/>,
    /// the one site every caller reaches (Settings, Onboarding, the REST API, sign-in).
    ///
    /// <para><b>Selection is STRUCTURAL.</b> The mutators are every PUBLIC method of RbacService whose
    /// body reaches <c>SaveUsers</c> or <c>SaveConfig</c>, directly or through another RbacService
    /// method (including compiler-generated closures), found by decoding
    /// <see cref="MethodBody.GetILAsByteArray"/> with I1ConfigStoreAnalyzer's decoder and resolving each
    /// call token with <see cref="Module.ResolveMethod(int, Type[], Type[])"/>. ⚠ A set measured off IL
    /// is specific to the build configuration it was read from; the lane runs this in the Release
    /// build (every build and test line carries <c>-c Release</c>), and <see cref="SelectMutators"/>
    /// refuses any other: it calls
    /// <see cref="ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn"/>
    /// before it reads any IL. <c>ProductCountGuardCensusTests</c> goes RED if this class stops
    /// reaching that guard.</para>
    ///
    /// <para><b>Rule 1:</b> each selected mutator takes a <c>string</c> parameter named <c>actor</c>,
    /// required. Exempt by name: both <c>RecordLogin</c> overloads (the actor is fixed inside, "sign-in
    /// auto-create (&lt;provider&gt;)", C-7) and <c>ValidateLocalLogin</c> (it writes LastLogin only,
    /// which the lane brief's section 7 rules is not audited). <b>Rule 2:</b> each selected mutator is
    /// DRIVEN on a temp store with a real <see cref="AuditLogService"/>, successfully and then refused
    /// and then with a failing write, and the entries are counted. A selected mutator with neither a
    /// driver nor a reviewed exemption fails <see cref="EverySelectedMutatorIsDrivenOrExempt"/>, so a
    /// new mutator cannot land unaudited and unnoticed.</para>
    /// </summary>
    public sealed class RbacAuditCompletenessTests : IDisposable
    {
        private const string Actor = "census-actor";
        private const string Password = "census-specimen-pw-1";   // a test specimen, not a credential

        private readonly string _dir;
        private readonly string _configPath;
        private readonly string _usersPath;
        private readonly List<AuditLogService> _audits = new();
        private readonly ITestOutputHelper _out;

        public RbacAuditCompletenessTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "rbac-audit-census-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _configPath = Path.Combine(_dir, "rbac-config.json");
            _usersPath = Path.Combine(_dir, "rbac-users.json");
        }

        public void Dispose()
        {
            foreach (var a in _audits) { try { a.Dispose(); } catch { /* test cleanup */ } }
            try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
        }

        // ── Selection, from IL ────────────────────────────────────────────────────────────────

        private static readonly Dictionary<string, string> RuleOneExempt = new()
        {
            ["RecordLogin/3"] = "the actor is fixed inside the method, \"sign-in auto-create (<provider>)\" (C-7)",
            ["RecordLogin/4"] = "the actor is fixed inside the method, \"sign-in auto-create (<provider>)\" (C-7)",
            ["ValidateLocalLogin/2"] = "writes LastLogin only; LastLogin writes are deliberately not audited (brief section 7)",
        };

        private static readonly Dictionary<string, string> RuleTwoExempt = new()
        {
            ["ValidateLocalLogin/2"] = "writes LastLogin only, which is not a sign-in-state change (brief section 7)",
        };

        private static string Key(MethodBase m) => m.Name + "/" + m.GetParameters().Length;

        private static IEnumerable<Type> SelfAndNested(Type t)
        {
            yield return t;
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                foreach (var x in SelfAndNested(n)) yield return x;
        }

        private static (Module, int) Id(MethodBase m) => (m.Module, m.MetadataToken);

        /// <summary>Every public RbacService method that reaches SaveUsers or SaveConfig.</summary>
        internal static List<MethodInfo> SelectMutators(ITestOutputHelper output)
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                typeof(RbacService).Assembly, output,
                "the mutator selection read from RbacService's Release IL: exactly two persist methods "
                + "(SaveUsers, SaveConfig) and every public method whose body reaches them");

            var type = typeof(RbacService);
            var all = SelfAndNested(type).SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods).ToList();
            var byId = all.GroupBy(Id).ToDictionary(g => g.Key, g => g.First());

            var reach = new HashSet<(Module, int)>(all
                .Where(m => m.DeclaringType == type && m.Name is "SaveUsers" or "SaveConfig")
                .Select(Id));
            Assert.Equal(2, reach.Count);   // both private persist methods were found

            var edges = all.ToDictionary(Id, m => Callees(m).Select(Id).Where(byId.ContainsKey).ToList());
            bool grew;
            do
            {
                grew = false;
                foreach (var (id, callees) in edges)
                    if (!reach.Contains(id) && callees.Any(reach.Contains)) { reach.Add(id); grew = true; }
            } while (grew);

            return reach.Select(id => byId[id]).OfType<MethodInfo>()
                .Where(m => m.DeclaringType == type && m.IsPublic && m.Name is not ("SaveUsers" or "SaveConfig"))
                .OrderBy(Key, StringComparer.Ordinal)
                .ToList();
        }

        private static IEnumerable<MethodBase> Callees(MethodBase m)
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null) yield break;
            foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
            {
                if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj
                    && ins.Op != OpCodes.Ldftn && ins.Op != OpCodes.Ldvirtftn) continue;
                var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                if (callee != null) yield return callee;
            }
        }

        [Fact]
        public void TheSelectionFindsTheKnownMutators()
        {
            var keys = SelectMutators(_out).Select(Key).ToList();
            _out.WriteLine("Selected (Release IL): " + string.Join(", ", keys));
            // Non-vacuity: the instrument sees the mutators this lane knows about. It is NOT the
            // enumeration; the next fact is.
            foreach (var known in new[] { "AddUser/2", "UpdateUser/2", "RemoveUser/2", "UpdateConfig/3",
                                          "EnableLocalPasswordSignIn/1", "RecordLogin/4",
                                          "ChangeUserRole/3", "SetUserEnabled/3", "MarkUserReviewed/4" })
                Assert.Contains(known, keys);
        }

        [Fact]
        public void RuleOne_EveryMutatorTakesARequiredActor()
        {
            var offenders = new List<string>();
            foreach (var m in SelectMutators(_out))
            {
                if (RuleOneExempt.ContainsKey(Key(m))) continue;
                var actor = m.GetParameters().FirstOrDefault(p => p.Name == "actor");
                if (actor == null || actor.ParameterType != typeof(string) || actor.IsOptional)
                    offenders.Add(Key(m));
            }
            Assert.True(offenders.Count == 0,
                "These RbacService methods reach SaveUsers or SaveConfig without a REQUIRED string actor, so "
                + "the audit entry they must write cannot name who made the change: " + string.Join(", ", offenders));
        }

        [Fact]
        public void EverySelectedMutatorIsDrivenOrExempt()
        {
            var selected = SelectMutators(_out).Select(Key).ToHashSet();
            var unaccounted = selected.Where(k => !Drivers.ContainsKey(k) && !RuleTwoExempt.ContainsKey(k)).ToList();
            var stale = Drivers.Keys.Concat(RuleTwoExempt.Keys).Where(k => !selected.Contains(k)).ToList();
            Assert.True(unaccounted.Count == 0,
                "These RbacService mutators are not driven by this census and have no reviewed exemption. Add a "
                + "driver below (success, refusal, failed write) or an exemption with its reason: "
                + string.Join(", ", unaccounted));
            Assert.True(stale.Count == 0, "These drivers or exemptions name no current mutator: " + string.Join(", ", stale));
        }

        // ── Rule 2: drive each one ────────────────────────────────────────────────────────────

        public enum Mode { Success, Refused, WriteFailed }

        public static TheoryData<string, Mode> EveryDriverAndMode()
        {
            var data = new TheoryData<string, Mode>();
            foreach (var k in Drivers.Keys.OrderBy(k => k, StringComparer.Ordinal))
                foreach (var mode in new[] { Mode.Success, Mode.Refused, Mode.WriteFailed })
                    data.Add(k, mode);
            return data;
        }

        [Theory]
        [MemberData(nameof(EveryDriverAndMode))]
        public void EachMutator_WritesItsEntries_OnlyAfterASuccessfulWrite(string key, Mode mode)
        {
            var d = Drivers[key];
            var (rbac, audit) = Prepare(mode, d.UsersStore, d.Config?.Invoke(), d.Seed?.Invoke() ?? Array.Empty<RbacUser>());

            var saved = d.Act(rbac);
            var entries = RbacEntries(audit);
            foreach (var e in entries) _out.WriteLine($"{mode} {key}: {e.EventType} {e.Message}");

            if (mode == Mode.Success)
            {
                Assert.True(saved, $"{key}: the driven write did not succeed, so this proves nothing");
                Assert.Equal(d.Expected, entries.Count);
                d.Check?.Invoke(entries);
            }
            else
            {
                Assert.False(saved, $"{key}: a {mode} write reported success");
                Assert.Empty(entries);
            }

            // Never a password or a hash, in any mode.
            foreach (var e in entries)
            {
                var text = e.Message + " " + string.Join(" ", e.Details.Values);
                Assert.DoesNotContain(Password, text);
                Assert.DoesNotContain("argon2id", text);
            }
        }

        private sealed record Driver(
            bool UsersStore,
            Func<RbacConfig>? Config,
            Func<RbacUser[]>? Seed,
            Func<RbacService, bool> Act,
            int Expected,
            Action<List<AuditLogEntry>>? Check);

        private static RbacUser Seeded(string email, string provider = AuthProviders.Local, string role = AppRoles.Viewer)
            => new() { Id = "seed-" + email, Email = email, DisplayName = email, Provider = provider, Role = role };

        private static RbacConfig AutoCreateConfig() => new() { RequireExplicitAccess = false, DefaultRole = AppRoles.Viewer };

        private static readonly Dictionary<string, Driver> Drivers = new()
        {
            ["AddUser/2"] = new(true, null, null,
                r => r.AddUser(new RbacUser { Email = "added@example.com", Provider = AuthProviders.Local, Role = AppRoles.Operator }, Actor) == StoreWriteOutcome.Saved,
                1, es => AssertEntry(es[0], AuditEventType.UserAdded, "AddedBy", "AddedUser", "added@example.com")),
            ["AddLocalUser/3"] = new(true, null, null,
                r => r.AddLocalUser(new RbacUser { Email = "local@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin }, Password, Actor) == StoreWriteOutcome.Saved,
                1, es => AssertEntry(es[0], AuditEventType.UserAdded, "AddedBy", "AddedUser", "local@example.com")),
            ["RemoveUser/2"] = new(true, null, () => new[] { Seeded("gone@example.com") },
                r => r.RemoveUser("seed-gone@example.com", Actor) == StoreWriteOutcome.Saved,
                1, es => AssertEntry(es[0], AuditEventType.UserRemoved, "RemovedBy", "RemovedUser", "gone@example.com")),
            ["UpdateUser/2"] = new(true, null, () => new[] { Seeded("promoted@example.com") },
                r =>
                {
                    var u = Seeded("promoted@example.com");
                    u.Role = AppRoles.Admin;
                    return r.UpdateUser(u, Actor) == StoreWriteOutcome.Saved;
                },
                1, es =>
                {
                    AssertEntry(es[0], AuditEventType.UserUpdated, "UpdatedBy", "UpdatedUser", "promoted@example.com");
                    Assert.Equal("Role", es[0].Details["Field"]);
                    Assert.Equal(AppRoles.Viewer, es[0].Details["OldValue"]);
                    Assert.Equal(AppRoles.Admin, es[0].Details["NewValue"]);
                }),
            // The one-field writes by id (brief 9d F2): each writes exactly the entry AuditedChanges gives
            // for its field. MarkUserReviewed writes NONE (a review changes nobody's access), so it is
            // driven with Expected 0: success must still be a real save, and refused/failed still nothing.
            ["ChangeUserRole/3"] = new(true, null, () => new[] { Seeded("role@example.com") },
                r => r.ChangeUserRole("seed-role@example.com", AppRoles.Operator, Actor) == StoreWriteOutcome.Saved,
                1, es =>
                {
                    AssertEntry(es[0], AuditEventType.UserUpdated, "UpdatedBy", "UpdatedUser", "role@example.com");
                    Assert.Equal("Role", es[0].Details["Field"]);
                    Assert.Equal(AppRoles.Viewer, es[0].Details["OldValue"]);
                    Assert.Equal(AppRoles.Operator, es[0].Details["NewValue"]);
                }),
            ["SetUserEnabled/3"] = new(true, null, () => new[] { Seeded("toggle@example.com") },
                r => r.SetUserEnabled("seed-toggle@example.com", false, Actor) == StoreWriteOutcome.Saved,
                1, es =>
                {
                    AssertEntry(es[0], AuditEventType.UserUpdated, "UpdatedBy", "UpdatedUser", "toggle@example.com");
                    Assert.Equal("Enabled", es[0].Details["Field"]);
                    Assert.Equal("True", es[0].Details["OldValue"]);
                    Assert.Equal("False", es[0].Details["NewValue"]);
                }),
            ["MarkUserReviewed/4"] = new(true, null, () => new[] { Seeded("reviewed@example.com") },
                r => r.MarkUserReviewed("seed-reviewed@example.com", DateTime.UtcNow, "reviewer", Actor) == StoreWriteOutcome.Saved
                     && r.GetUsers().Single().LastReviewedBy == "reviewer",
                0, null),
            ["SetPassword/3"] = new(true, null, () => new[] { Seeded("pw@example.com") },
                r => r.SetPassword("seed-pw@example.com", Password, Actor),
                1, es =>
                {
                    AssertEntry(es[0], AuditEventType.UserUpdated, "UpdatedBy", "UpdatedUser", "pw@example.com");
                    Assert.Equal("Password", es[0].Details["Field"]);
                    Assert.Equal("(none)", es[0].Details["OldValue"]);
                    Assert.Equal("(set)", es[0].Details["NewValue"]);
                }),
            ["SetInitialLocalPassword/3"] = new(true, null, () => new[] { Seeded("first@example.com") },
                r => r.SetInitialLocalPassword("seed-first@example.com", Password, Actor) == StoreWriteOutcome.Saved,
                1, es =>
                {
                    AssertEntry(es[0], AuditEventType.UserUpdated, "UpdatedBy", "UpdatedUser", "first@example.com");
                    Assert.Equal("Password", es[0].Details["Field"]);
                }),
            ["UpdateConfig/3"] = new(false, () => new RbacConfig(), null,
                r =>
                {
                    var c = new RbacConfig();
                    c.LocalPassword.Enabled = true;
                    c.Windows.Enabled = true;
                    c.Windows.AllowedDomains.Add("CONTOSO");
                    return r.UpdateConfig(c, Actor) == StoreWriteOutcome.Saved;
                },
                1, es =>
                {
                    var e = es[0];
                    Assert.Equal(AuditEventType.ConfigurationChange, e.EventType);
                    Assert.Equal("RBAC", e.Details["ConfigType"]);
                    Assert.Equal(Actor, e.Details["ChangedBy"]);
                    Assert.Contains("LocalPassword.Enabled=False", e.Details["OldValue"]);
                    Assert.Contains("LocalPassword.Enabled=True", e.Details["NewValue"]);
                    Assert.Contains("Windows.AllowedDomains=[CONTOSO]", e.Details["NewValue"]);
                }),
            ["EnableLocalPasswordSignIn/1"] = new(false, () => new RbacConfig(), null,
                r => r.EnableLocalPasswordSignIn(Actor) == StoreWriteOutcome.Saved,
                1, es =>   // ONE, not two: it must not also log through UpdateConfig
                {
                    Assert.Equal("RBAC", es[0].Details["ConfigType"]);
                    Assert.Equal(Actor, es[0].Details["ChangedBy"]);
                    Assert.Contains("LocalPassword.Enabled=True", es[0].Details["NewValue"]);
                }),
            ["RecordLogin/3"] = new(true, AutoCreateConfig, null,
                r => r.RecordLogin("signed.in@example.com", "Signed In", AuthProviders.Google) != null
                     && r.GetUserByEmail("signed.in@example.com") != null && PersistedOnDisk(r),
                1, es => AssertEntry(es[0], AuditEventType.UserAdded, "AddedBy", "AddedUser", "signed.in@example.com",
                                     actor: "sign-in auto-create (google)")),
            ["RecordLogin/4"] = new(true, AutoCreateConfig, null,
                r => r.RecordLogin(@"CONTOSO\newcomer", "Newcomer", AuthProviders.Windows, "S-1-5-21-1-2-3-1001") != null
                     && PersistedOnDisk(r),
                1, es => AssertEntry(es[0], AuditEventType.UserAdded, "AddedBy", "AddedUser", @"CONTOSO\newcomer",
                                     actor: "sign-in auto-create (windows)")),
        };

        /// <summary>
        /// RecordLogin returns the user whether or not the write landed (by design: its answer is an
        /// authorization one), so "succeeded" for the census means the record reached the disk.
        /// </summary>
        private static bool PersistedOnDisk(RbacService r)
        {
            var path = (string)typeof(RbacService).GetField("_usersPath", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(r)!;
            return File.Exists(path) && File.ReadAllText(path).Length > 2
                   && new RbacService(NullLogger<RbacService>.Instance,
                          (string)typeof(RbacService).GetField("_configPath", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(r)!,
                          path).GetUsers().Count > 0;
        }

        private static void AssertEntry(AuditLogEntry e, AuditEventType type, string byKey, string targetKey, string target,
                                        string actor = Actor)
        {
            Assert.Equal(type, e.EventType);
            Assert.Equal(actor, e.Details[byKey]);
            Assert.Equal(target, e.Details[targetKey]);
        }

        // ── rig ───────────────────────────────────────────────────────────────────────────────

        private (RbacService Rbac, AuditLogService Audit) Prepare(Mode mode, bool usersStore, RbacConfig? config, RbacUser[] seed)
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(config ?? new RbacConfig()));
            if (seed.Length > 0) File.WriteAllText(_usersPath, JsonSerializer.Serialize(seed.ToList()));

            if (mode == Mode.Refused)
            {
                // The damaged shapes RbacDamagedStoreWriteTests drives: the file exists and does not load.
                if (usersStore) File.WriteAllText(_usersPath, "[{\"email\": \"real.admin@contoso.com\", \"ro");
                else File.WriteAllText(_configPath, "{\"enabled\": true, \"windows\": {\"enab");
            }

            var (rbac, audit) = Build();

            if (mode == Mode.WriteFailed)
                // ConfigStoreWriteGuardTests' real fault: the atomic write's temp path is a directory.
                Directory.CreateDirectory((usersStore ? _usersPath : _configPath) + ".tmp");

            return (rbac, audit);
        }

        private (RbacService Rbac, AuditLogService Audit) Build()
        {
            var audit = new AuditLogService(Path.Combine(_dir, "audit-" + _audits.Count), startFlushTimer: false);
            _audits.Add(audit);
            return (new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath, audit), audit);
        }

        /// <summary>The entries this invariant is about: user changes, and RBAC / AdminGuard configuration changes.</summary>
        internal static List<AuditLogEntry> RbacEntries(AuditLogService audit)
        {
            audit.Flush();
            return audit.ReadEntries(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(2)).Entries
                .Where(e => e.EventType is AuditEventType.UserAdded or AuditEventType.UserRemoved or AuditEventType.UserUpdated
                            || (e.EventType == AuditEventType.ConfigurationChange
                                && e.Details.TryGetValue("ConfigType", out var t) && t is "RBAC" or "AdminGuard"))
                .OrderBy(e => e.Timestamp)
                .ToList();
        }

        // ── The facts the brief names ─────────────────────────────────────────────────────────

        [Fact]
        public void UpdateUser_CountsOnlyTheFieldsThatDecideAccess()
        {
            File.WriteAllText(_usersPath, JsonSerializer.Serialize(new List<RbacUser> { Seeded("u@example.com") }));
            var (rbac, audit) = Build();

            var both = rbac.GetUsers().Single();
            both.Role = AppRoles.Operator;
            both.Enabled = false;
            Assert.Equal(StoreWriteOutcome.Saved, rbac.UpdateUser(both, Actor));
            Assert.Equal(new[] { "Role", "Enabled" }, RbacEntries(audit).Select(e => e.Details["Field"]).ToArray());

            var reviewed = rbac.GetUsers().Single();
            reviewed.LastReviewedAt = DateTime.UtcNow;
            reviewed.LastReviewedBy = Actor;
            Assert.Equal(StoreWriteOutcome.Saved, rbac.UpdateUser(reviewed, Actor));
            Assert.Equal(2, RbacEntries(audit).Count);   // LastReviewed-only writes nothing more
        }

        /// <summary>
        /// A whole-record caller's shape (Settings.ChangeUserRole until brief 9d F2 moved it to
        /// RbacService.ChangeUserRole by id): mutate an element of GetUsers(), then UpdateUser it. Before
        /// this lane GetUsers handed out the LIVE record, so the store had already changed and
        /// UpdateUser could not see a difference; this fact goes RED if that returns.
        /// </summary>
        [Fact]
        public void ASettingsShapedChange_EmitsExactlyOneRoleEntry()
        {
            File.WriteAllText(_usersPath, JsonSerializer.Serialize(new List<RbacUser> { Seeded("shaped@example.com") }));
            var (rbac, audit) = Build();

            var row = rbac.GetUsers().Single();
            row.Role = AppRoles.Admin;
            Assert.Equal(StoreWriteOutcome.Saved, rbac.UpdateUser(row, Actor));

            var e = Assert.Single(RbacEntries(audit));
            Assert.Equal("Role", e.Details["Field"]);
            Assert.Equal(AppRoles.Viewer, e.Details["OldValue"]);
            Assert.Equal(AppRoles.Admin, e.Details["NewValue"]);
        }

        /// <summary>
        /// Every public read that hands out a stored record hands out a COPY: mutating it changes
        /// neither the store nor what ResolvePrincipal answers. The SET is enumerated from the type:
        /// every public RbacService method whose return type is, contains or wraps an RbacUser must be
        /// driven here.
        /// </summary>
        [Fact]
        public void MutatingARecordThisServiceHandedOut_ChangesNothingInTheStore()
        {
            var windows = Seeded(@"CONTOSO\alice", AuthProviders.Windows, AppRoles.Viewer);
            var local = Seeded("bob@example.com", AuthProviders.Local, AppRoles.Viewer);
            local.PasswordHash = RbacService.HashPassword(Password);
            var config = AutoCreateConfig();
            config.LocalPassword.Enabled = true;
            File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
            File.WriteAllText(_usersPath, JsonSerializer.Serialize(new List<RbacUser> { windows, local }));
            var (rbac, _) = Build();

            var driven = new Dictionary<string, Func<RbacUser?>>
            {
                ["GetUsers"] = () => rbac.GetUsers().Single(u => u.Email == "bob@example.com"),
                ["GetUserByEmail"] = () => rbac.GetUserByEmail("bob@example.com"),
                ["FindUser"] = () => rbac.FindUser(AuthProviders.Windows, @"CONTOSO\alice"),
                ["ResolvePrincipal"] = () => rbac.ResolvePrincipal(AuthProviders.Windows, @"CONTOSO\alice").User,
                ["RecordLogin"] = () => rbac.RecordLogin(@"CONTOSO\alice", "Alice", AuthProviders.Windows),
                ["ValidateLocalLogin"] = () => rbac.ValidateLocalLogin("bob@example.com", Password),
            };

            // The SET, from the type: a new read that hands out a record must join the table above. Any
            // public return type that is, or is an IEnumerable of, RbacUser, plus PrincipalResolution
            // (brief 9d F9: an IReadOnlyList<RbacUser> or an array must not slip past an exact-type match).
            static Type Unwrap(Type t) => Nullable.GetUnderlyingType(t) ?? t;
            var handsOutRecords = typeof(RbacService).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => Unwrap(m.ReturnType) == typeof(RbacUser)
                            || typeof(IEnumerable<RbacUser>).IsAssignableFrom(m.ReturnType)
                            || Unwrap(m.ReturnType) == typeof(RbacService.PrincipalResolution))
                .Select(m => m.Name).Distinct().ToList();
            Assert.Empty(handsOutRecords.Except(driven.Keys));

            foreach (var (name, read) in driven)
            {
                var got = read();
                Assert.NotNull(got);
                got!.Role = AppRoles.Admin;
                got.Enabled = false;
                got.PasswordHash = null;

                Assert.All(rbac.GetUsers(), u => Assert.Equal(AppRoles.Viewer, u.Role));
                Assert.All(rbac.GetUsers(), u => Assert.True(u.Enabled, name + " handed out a live record"));
                Assert.Equal(AppRoles.Viewer, rbac.ResolvePrincipal(AuthProviders.Windows, @"CONTOSO\alice").Role);
                Assert.NotNull(rbac.ValidateLocalLogin("bob@example.com", Password));
            }
        }

        [Fact]
        public void RecordLoginAutoCreate_OverADamagedStore_WritesNoAuditEntry()
        {
            var (rbac, audit) = Prepare(Mode.Refused, usersStore: true, AutoCreateConfig(), Array.Empty<RbacUser>());
            Assert.NotNull(rbac.RecordLogin("someone@example.com", "Someone", AuthProviders.Google));   // held in memory only
            Assert.Empty(RbacEntries(audit));
        }

        [Fact]
        public void RecordLogin_ForAnExistingAccount_WritesNoAuditEntry()
        {
            var (rbac, audit) = Prepare(Mode.Success, usersStore: true, AutoCreateConfig(), new[] { Seeded("known@example.com", AuthProviders.Google) });
            Assert.NotNull(rbac.RecordLogin("known@example.com", "Known", AuthProviders.Google));
            Assert.Empty(RbacEntries(audit));
        }

        [Fact]
        public void TheConfigSummary_NamesEveryNonSecretLeaf_AndNoSecret()
        {
            var c = new RbacConfig { Enabled = true };
            c.Google.ClientSecret = "google-secret-value";
            c.Microsoft.ClientSecret = "microsoft-secret-value";
            c.Windows.AllowedDomains.Add("CONTOSO");

            var summary = RbacService.DescribeConfigForAudit(c);
            _out.WriteLine(summary);

            foreach (var leaf in new[] { "Enabled=True", "RequireExplicitAccess=", "DefaultRole=", "Google.Enabled=", "Google.ClientId=",
                                         "Google.AllowedDomain=", "Microsoft.Enabled=", "Microsoft.ClientId=", "Microsoft.AllowedDomain=",
                                         "Windows.Enabled=", "Windows.AllowedDomains=[CONTOSO]", "LocalPassword.Enabled=" })
                Assert.Contains(leaf, summary);
            Assert.DoesNotContain("ClientSecret", summary);
            Assert.DoesNotContain("secret-value", summary);
        }

        [Fact]
        public void AReplacedUnreadableConfig_SaysThePriorValueIsUnknown()
        {
            File.WriteAllText(_configPath, "{\"enabled\": true, \"windows\": {\"enab");
            var (rbac, audit) = Build();

            Assert.Equal(StoreWriteOutcome.Saved,
                rbac.UpdateConfig(new RbacConfig(), Actor, StoreWriteIntent.ReplaceUnreadableStore));
            var e = Assert.Single(RbacEntries(audit));
            Assert.StartsWith("(unknown: ", e.Details["OldValue"]);
            Assert.Contains("did not load", e.Details["OldValue"]);
        }

        // ── REST: which identity HttpContext.User carries (measured on the shipped /api pipeline) ──

        /// <summary>
        /// MEASURED, not assumed: through ApiSurfaceHost (a throwaway Kestrel instance on a random
        /// port, composed in ServerModeService's order), an API-key request carries NO authenticated
        /// HttpContext.User (the key middleware only marks HttpContext.Items), so the entry names
        /// "API key". A request the API key authorised names "API key" even when it also carries a
        /// session cookie, because that cookie may be a Viewer's who could not have made the call alone
        /// (brief 9d F4, the gate's G3 row). A cookie-only request names that principal.
        /// </summary>
        [Theory]
        [InlineData(true, false, "API key", AppRoles.Admin)]
        [InlineData(true, true, "API key", AppRoles.Admin)]
        [InlineData(true, true, "API key", AppRoles.Viewer)]
        [InlineData(false, true, ApiSurfaceHost.AdminPrincipal, AppRoles.Admin)]
        public async Task RestUserRoutes_NameTheirCaller(bool withApiKey, bool withCookie, string expectedActor, string cookieRole)
        {
            var config = new RbacConfig { Enabled = true };
            config.Windows.Enabled = true;
            var users = new List<RbacUser>
            {
                new()
                {
                    Email = ApiSurfaceHost.AdminPrincipal, DisplayName = "API admin",
                    Provider = AuthProviders.Windows, Role = AppRoles.Admin,
                },
            };
            if (cookieRole == AppRoles.Viewer)
                users.Add(new RbacUser
                {
                    Email = ApiSurfaceHost.ViewerPrincipal, DisplayName = "API viewer",
                    Provider = AuthProviders.Windows, Role = AppRoles.Viewer,
                });
            await using var host = await ApiSurfaceHost.StartAsync(
                apiKey: withApiKey ? ApiSurfaceHost.TestApiKey : null, config: config, users: users.ToArray());
            using var client = ApiSurfaceHost.CookieClient(host.LoopbackBase);
            if (withCookie) await host.SignInAsync(client, cookieRole);

            var body = new StringContent(
                JsonSerializer.Serialize(new { email = "rest.added@example.com", provider = "google", role = "viewer" }),
                Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rbac/users") { Content = body };
            if (withApiKey) request.Headers.Add("X-API-Key", ApiSurfaceHost.TestApiKey);
            using var response = await client.SendAsync(request);
            _out.WriteLine($"key={withApiKey} cookie={withCookie} ({cookieRole}): {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            var added = RbacEntries(host.Service<AuditLogService>())
                .Where(e => e.EventType == AuditEventType.UserAdded).ToList();
            var e = Assert.Single(added);
            _out.WriteLine("AddedBy = " + e.Details["AddedBy"]);
            Assert.Equal(expectedActor, e.Details["AddedBy"]);
            Assert.Equal("rest.added@example.com", e.Details["AddedUser"]);
        }
    }
}
