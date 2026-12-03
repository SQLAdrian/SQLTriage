/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using StoreWriteOutcome = SQLTriage.Data.StoreWriteOutcome;

namespace SQLTriage.Tests
{
    public class RbacServiceTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _configPath;
        private readonly string _usersPath;

        public RbacServiceTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "rbac-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _configPath = Path.Combine(_tempDir, "rbac-config.json");
            _usersPath = Path.Combine(_tempDir, "rbac-users.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup; ignore */ }
        }

        private RbacService NewService(RbacConfig? config = null)
        {
            if (config != null)
                File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
            return new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath);
        }

        // ── Local accounts get a password in ONE write (lane signin-onboarding-followups, I-2) ──

        private const string LocalPw = "local-account-specimen-1";   // a test specimen, not a credential

        private static RbacUser LocalAccount(string email, string? hash = null) =>
            new() { Email = email, DisplayName = email, Provider = AuthProviders.Local, Role = AppRoles.Admin, PasswordHash = hash };

        [Fact]
        public void AddLocalUser_WritesTheRecordWithAVerifyingHash_InOneCall()
        {
            var config = new RbacConfig();
            config.LocalPassword.Enabled = true;
            var rbac = NewService(config);
            var user = LocalAccount("one.write@example.com");

            Assert.Equal(StoreWriteOutcome.Saved, rbac.AddLocalUser(user, LocalPw, "test-actor"));

            // Read back through a NEW service, so the hash is proved on disk and not in memory.
            var reloaded = NewService();
            var stored = Assert.Single(reloaded.GetUsers());
            Assert.Equal(AuthProviders.Local, stored.Provider);
            Assert.True(RbacService.VerifyPassword(LocalPw, stored.PasswordHash!), "the stored hash does not verify");
            Assert.NotNull(reloaded.ValidateLocalLogin("one.write@example.com", LocalPw));
            Assert.Null(user.PasswordHash);   // the caller's object is not the stored record
        }

        [Theory]
        [InlineData(AuthProviders.Google)]
        [InlineData(AuthProviders.Microsoft)]
        [InlineData(AuthProviders.Windows)]
        public void AddLocalUser_RefusesANonLocalProvider_WritingNothing(string provider)
        {
            var rbac = NewService();
            var user = new RbacUser { Email = "not.local@example.com", Provider = provider, Role = AppRoles.Admin };

            Assert.NotEqual(StoreWriteOutcome.Saved, rbac.AddLocalUser(user, LocalPw, "test-actor"));
            Assert.False(File.Exists(_usersPath), "a refused create wrote the user store");
            Assert.Empty(rbac.GetUsers());
        }

        [Theory]
        [InlineData("")]
        [InlineData("elevenchars")]
        public void AddLocalUser_RefusesAnEmptyOrShortPassword_WritingNothing(string password)
        {
            Assert.True(password.Length < RbacService.MinimumLocalPasswordLength);
            var rbac = NewService();

            Assert.NotEqual(StoreWriteOutcome.Saved, rbac.AddLocalUser(LocalAccount("short@example.com"), password, "test-actor"));
            Assert.False(File.Exists(_usersPath), "a refused create wrote the user store");
            Assert.Empty(rbac.GetUsers());
        }

        [Fact]
        public void AddLocalUser_RefusesAUserStoreThatDidNotLoad_WritingNothing()
        {
            // The truncated shape RbacDamagedStoreWriteTests drives for the user store.
            File.WriteAllText(_usersPath, "[{\"email\": \"real.admin@contoso.com\", \"ro");
            var before = File.ReadAllBytes(_usersPath);
            var rbac = NewService();

            Assert.Equal(StoreWriteOutcome.RefusedStoreUnreadable, rbac.AddLocalUser(LocalAccount("new@example.com"), LocalPw, "test-actor"));
            Assert.Equal(before, File.ReadAllBytes(_usersPath));
            Assert.Empty(rbac.GetUsers());
        }

        [Fact]
        public void AddLocalUser_PassesValidateLocalLogin_AndADuplicateIsNotWritten()
        {
            var rbac = NewService();
            Assert.Equal(StoreWriteOutcome.Saved, rbac.AddLocalUser(LocalAccount("dup@example.com"), LocalPw, "test-actor"));
            Assert.NotNull(rbac.ValidateLocalLogin("dup@example.com", LocalPw));

            var before = File.ReadAllBytes(_usersPath);
            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.AddLocalUser(LocalAccount("dup@example.com"), "another-password-1", "test-actor"));
            Assert.Equal(before, File.ReadAllBytes(_usersPath));
            Assert.Null(rbac.ValidateLocalLogin("dup@example.com", "another-password-1"));
        }

        [Theory]
        [InlineData(AuthProviders.Google)]
        [InlineData(AuthProviders.Microsoft)]
        [InlineData(AuthProviders.Windows)]
        public void SetInitialLocalPassword_RefusesANonLocalRow(string provider)
        {
            var rbac = NewService();
            var row = new RbacUser
            {
                Email = AuthProviders.IsWindows(provider) ? @"MSI\someone" : "someone@example.com",
                Provider = provider,
                Role = AppRoles.Admin,
            };
            Assert.Equal(StoreWriteOutcome.Saved, rbac.AddUser(row, "test-actor"));
            var before = File.ReadAllBytes(_usersPath);

            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.SetInitialLocalPassword(row.Id, LocalPw, "test-actor"));
            Assert.Equal(before, File.ReadAllBytes(_usersPath));
            Assert.Null(rbac.GetUsers().Single().PasswordHash);
        }

        [Fact]
        public void SetInitialLocalPassword_RefusesALocalRowThatAlreadyHasAPassword()
        {
            var rbac = NewService();
            var original = RbacService.HashPassword("the-original-password");
            var row = LocalAccount("hashed@example.com", original);
            Assert.Equal(StoreWriteOutcome.Saved, rbac.AddUser(row, "test-actor"));
            var before = File.ReadAllBytes(_usersPath);

            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.SetInitialLocalPassword(row.Id, LocalPw, "test-actor"));

            Assert.Equal(before, File.ReadAllBytes(_usersPath));                            // disk
            Assert.Equal(original, rbac.GetUsers().Single().PasswordHash);                  // memory
            Assert.Equal(original, NewService().GetUsers().Single().PasswordHash);          // and a restart
            Assert.Null(rbac.ValidateLocalLogin("hashed@example.com", LocalPw));            // never a reset
            Assert.NotNull(rbac.ValidateLocalLogin("hashed@example.com", "the-original-password"));
        }

        [Fact]
        public void SetInitialLocalPassword_MatchesById_NeverByEmail()
        {
            var rbac = NewService();
            var target = LocalAccount("target@example.com");
            Assert.Equal(StoreWriteOutcome.Saved, rbac.AddUser(target, "test-actor"));
            // A second local row whose identity key IS the target's Id string. The old SetPassword
            // matched Email first, so it would have written this row.
            var decoy = LocalAccount(target.Id);
            Assert.Equal(StoreWriteOutcome.Saved, rbac.AddUser(decoy, "test-actor"));

            Assert.Equal(StoreWriteOutcome.Saved, rbac.SetInitialLocalPassword(target.Id, LocalPw, "test-actor"));

            var users = NewService().GetUsers();
            Assert.True(RbacService.VerifyPassword(LocalPw, users.Single(u => u.Id == target.Id).PasswordHash!));
            Assert.Null(users.Single(u => u.Id == decoy.Id).PasswordHash);
            Assert.NotNull(NewService().ValidateLocalLogin("target@example.com", LocalPw));
            Assert.Equal(StoreWriteOutcome.NothingToWrite, rbac.SetInitialLocalPassword("no-such-id", LocalPw, "test-actor"));
        }

        // ── The permission matrix ───────────────────────────────────────
        //
        // Admin-only:    settings, manage_servers, manage_users, manage_alerts
        // Admin+Operator:execute_checks, run_scripts, export_data, acknowledge_alerts
        // Everyone:      view_dashboard, view_results, view_audit_log
        // Unknown perm:  admin-only (deny by default)
        //
        // REROUTED 2026-08-17 (the chokepoint lane). These 22 assertions called the static
        // RbacService.HasPermission directly. That method is now PRIVATE — the structural close of
        // the seven-round census arms race — so the old spelling does not compile from here, and
        // InternalsVisibleTo does not help because private is not internal. They go through Matrix()
        // below, which reaches the same table through the shipped public gate.

        private RbacService? _matrix;

        /// <summary>
        /// The permission matrix, asked through the only public door that still leads to it.
        ///
        /// <para><b>Why a null proof is exactly the matrix, in both directions.</b>
        /// <see cref="RbacService.IsAuthorized(string, string, AppUserState.BootstrapEligibilityProof)"/>
        /// is three lines: it reads the hatch term as <c>proof is not null</c>, then answers
        /// <c>bootstrapEligible || HasPermission(role, permission)</c> when RBAC is not enforced and
        /// <c>HasPermission(role, permission)</c> when it is. A null proof collapses the first to the
        /// second, so the answer is the raw table whichever branch runs — no coverage is traded for
        /// the reroute. (Until 2026-08-17 that argument was written about a <c>bool false</c>; the
        /// capability-token lane replaced the parameter, and null is now what "ineligible" is
        /// spelled as. The collapse is the same collapse.)</para>
        ///
        /// <para><b>What the theory below pins, and what it does not — corrected 2026-08-17.</b> This
        /// paragraph used to say that if someone changed those lines the theory would go red rather
        /// than these 22 assertions quietly measuring something else. That claimed more than the
        /// measurement. <see cref="TheMatrixIsWhatBootstrapIneligibleMeans_UnderEnforcementAndWithout"/>
        /// compares an ENFORCED service against a DORMANT one for SIX (role, permission) pairs with a
        /// null proof, and asserts the two agree. So it pins the collapse — the two branches answering
        /// alike for an ineligible caller — on those six pairs and no others. An edit that moved BOTH
        /// branches the same way, or that changed a pair outside the six, would leave it green. What
        /// it buys is real and it is narrow: the reroute's premise is exercised rather than argued,
        /// on the pairs that separate the three roles and the deny-by-default case.</para>
        /// </summary>
        private bool Matrix(string role, string permission)
            => (_matrix ??= NewService()).IsAuthorized(role, permission, bootstrapProof: null);

        /// <summary>
        /// The premise <see cref="Matrix"/> rests on, exercised instead of argued: a
        /// bootstrap-INELIGIBLE caller gets the same answer whether or not the install is enforcing,
        /// on these six pairs. Enforcement changes what the hatch is worth, never what the table says.
        /// </summary>
        [Theory]
        [InlineData(AppRoles.Admin, "settings")]
        [InlineData(AppRoles.Operator, "settings")]
        [InlineData(AppRoles.Viewer, "settings")]
        [InlineData(AppRoles.Operator, "run_scripts")]
        [InlineData(AppRoles.Viewer, "view_dashboard")]
        [InlineData(AppRoles.Viewer, "delete_universe")]
        public void TheMatrixIsWhatBootstrapIneligibleMeans_UnderEnforcementAndWithout(
            string role, string permission)
        {
            // Dormant: no config file at all, so Enabled is false and IsRbacEnforced() is false.
            var dormant = new RbacService(
                NullLogger<RbacService>.Instance,
                Path.Combine(_tempDir, "dormant-config.json"),
                Path.Combine(_tempDir, "dormant-users.json"));
            Assert.False(dormant.IsRbacEnforced());

            // Enforced: RBAC on, a usable sign-in method, and an admin who can actually use it.
            var enforcedConfig = new RbacConfig { Enabled = true };
            enforcedConfig.LocalPassword.Enabled = true;
            var enforcedConfigPath = Path.Combine(_tempDir, "enforced-config.json");
            var enforcedUsersPath = Path.Combine(_tempDir, "enforced-users.json");
            File.WriteAllText(enforcedConfigPath, JsonSerializer.Serialize(enforcedConfig));
            File.WriteAllText(enforcedUsersPath, JsonSerializer.Serialize(new[]
            {
                new RbacUser
                {
                    Email = "admin@example.com",
                    Provider = AuthProviders.Local,
                    Role = AppRoles.Admin,
                    Enabled = true,
                    PasswordHash = RbacService.HashPassword("correct horse battery staple"),
                }
            }));
            var enforced = new RbacService(
                NullLogger<RbacService>.Instance, enforcedConfigPath, enforcedUsersPath);
            Assert.True(enforced.IsRbacEnforced());

            Assert.Equal(
                enforced.IsAuthorized(role, permission, bootstrapProof: null),
                dormant.IsAuthorized(role, permission, bootstrapProof: null));
        }

        [Theory]
        [InlineData("settings")]
        [InlineData("manage_servers")]
        [InlineData("manage_users")]
        [InlineData("manage_alerts")]
        public void HasPermission_AdminOnlyPermissions_GrantsAdmin(string permission)
        {
            Assert.True(Matrix(AppRoles.Admin, permission));
        }

        [Theory]
        [InlineData("settings")]
        [InlineData("manage_servers")]
        [InlineData("manage_users")]
        [InlineData("manage_alerts")]
        public void HasPermission_AdminOnlyPermissions_DeniesOperator(string permission)
        {
            Assert.False(Matrix(AppRoles.Operator, permission));
        }

        [Theory]
        [InlineData("settings")]
        [InlineData("manage_servers")]
        [InlineData("manage_users")]
        [InlineData("manage_alerts")]
        public void HasPermission_AdminOnlyPermissions_DeniesViewer(string permission)
        {
            Assert.False(Matrix(AppRoles.Viewer, permission));
        }

        [Theory]
        [InlineData("execute_checks")]
        [InlineData("run_scripts")]
        [InlineData("export_data")]
        [InlineData("acknowledge_alerts")]
        public void HasPermission_OperatorPermissions_GrantsAdminAndOperator(string permission)
        {
            Assert.True(Matrix(AppRoles.Admin, permission));
            Assert.True(Matrix(AppRoles.Operator, permission));
        }

        [Theory]
        [InlineData("execute_checks")]
        [InlineData("run_scripts")]
        [InlineData("export_data")]
        [InlineData("acknowledge_alerts")]
        public void HasPermission_OperatorPermissions_DeniesViewer(string permission)
        {
            Assert.False(Matrix(AppRoles.Viewer, permission));
        }

        [Theory]
        [InlineData("view_dashboard")]
        [InlineData("view_results")]
        [InlineData("view_audit_log")]
        public void HasPermission_ViewerPermissions_GrantsEveryone(string permission)
        {
            Assert.True(Matrix(AppRoles.Admin, permission));
            Assert.True(Matrix(AppRoles.Operator, permission));
            Assert.True(Matrix(AppRoles.Viewer, permission));
        }

        [Theory]
        [InlineData("unknown_permission")]
        [InlineData("delete_universe")]
        [InlineData("")]
        public void HasPermission_UnknownPermission_DefaultsToAdminOnly(string permission)
        {
            Assert.True(Matrix(AppRoles.Admin, permission));
            Assert.False(Matrix(AppRoles.Operator, permission));
            Assert.False(Matrix(AppRoles.Viewer, permission));
        }

        [Fact]
        public void HasPermission_GarbageRole_DeniesEvenViewerPermissions()
        {
            // A user with an unrecognised role string still gets viewer perms because
            // the matrix returns true for everyone on view-only permissions.
            Assert.True(Matrix("garbage-role", "view_dashboard"));
            // But not admin or operator perms.
            Assert.False(Matrix("garbage-role", "manage_users"));
            Assert.False(Matrix("garbage-role", "execute_checks"));
        }

        [Fact]
        public void HasPermission_RoleComparison_IsCaseInsensitive()
        {
            // Role match is normalised to lowercase — matches HasRole() and tolerates
            // whatever casing the OAuth provider/cookie hands in.
            Assert.True(Matrix(AppRoles.Admin, "settings"));
            Assert.True(Matrix("ADMIN", "settings"));
            Assert.True(Matrix("Admin", "settings"));
            Assert.False(Matrix("admin-typo", "settings"));
        }

        [Fact]
        public void HasPermission_NullRole_DeniesEverythingExceptViewPermissions()
        {
            // null role is treated as empty string — matches no role constant,
            // so only the universal view perms (which return true unconditionally)
            // are allowed.
            Assert.True(Matrix(null!, "view_dashboard"));
            Assert.False(Matrix(null!, "settings"));
            Assert.False(Matrix(null!, "execute_checks"));
        }

        // ── Argon2id password hashing ───────────────────────────────────

        [Fact]
        public void HashPassword_AcceptsAndRoundTrips()
        {
            var hash = RbacService.HashPassword("hunter2");
            Assert.StartsWith("argon2id$v=19$", hash);
            Assert.True(RbacService.VerifyPassword("hunter2", hash));
        }

        [Fact]
        public void HashPassword_TwoCallsSameInput_ProduceDifferentHashes()
        {
            // Random salt — identical passwords must never hash to the same string.
            var a = RbacService.HashPassword("samepassword");
            var b = RbacService.HashPassword("samepassword");
            Assert.NotEqual(a, b);
            // But both verify against the original.
            Assert.True(RbacService.VerifyPassword("samepassword", a));
            Assert.True(RbacService.VerifyPassword("samepassword", b));
        }

        [Fact]
        public void HashPassword_EmptyOrNull_Throws()
        {
            Assert.ThrowsAny<ArgumentException>(() => RbacService.HashPassword(""));
            Assert.ThrowsAny<ArgumentException>(() => RbacService.HashPassword(null!));
        }

        [Fact]
        public void VerifyPassword_WrongPassword_ReturnsFalse()
        {
            var hash = RbacService.HashPassword("correct");
            Assert.False(RbacService.VerifyPassword("wrong", hash));
        }

        [Fact]
        public void VerifyPassword_UnicodePassword_RoundTrips()
        {
            var pw = "пароль🔑漢字";
            var hash = RbacService.HashPassword(pw);
            Assert.True(RbacService.VerifyPassword(pw, hash));
            Assert.False(RbacService.VerifyPassword("парол🔑漢字", hash));  // one char different
        }

        [Theory]
        [InlineData("")]
        [InlineData("plain text")]
        [InlineData("argon2id$wrong")]
        [InlineData("argon2id$v=19$m=19456,t=2,p=1$badbase64$alsobadbase64")]
        [InlineData("$$$$$")]
        public void VerifyPassword_MalformedHash_ReturnsFalseInsteadOfThrowing(string storedHash)
        {
            Assert.False(RbacService.VerifyPassword("anypassword", storedHash));
        }

        [Theory]
        [InlineData(null, "abc")]
        [InlineData("", "argon2id$...")]
        [InlineData("abc", null)]
        public void VerifyPassword_NullOrEmptyInputs_ReturnFalse(string? password, string? storedHash)
        {
            Assert.False(RbacService.VerifyPassword(password!, storedHash!));
        }

        [Fact]
        public void VerifyPassword_TamperedHashByte_ReturnsFalse()
        {
            // Flip one byte in the stored hash's hash component → should NOT verify.
            var hash = RbacService.HashPassword("password");
            var parts = hash.Split('$');
            var hashBytes = Convert.FromBase64String(parts[4]);
            hashBytes[0] ^= 0xFF;
            parts[4] = Convert.ToBase64String(hashBytes);
            var tampered = string.Join('$', parts);
            Assert.False(RbacService.VerifyPassword("password", tampered));
        }

        [Fact]
        public void VerifyPassword_TamperedSaltByte_ReturnsFalse()
        {
            var hash = RbacService.HashPassword("password");
            var parts = hash.Split('$');
            var salt = Convert.FromBase64String(parts[3]);
            salt[0] ^= 0xFF;
            parts[3] = Convert.ToBase64String(salt);
            var tampered = string.Join('$', parts);
            Assert.False(RbacService.VerifyPassword("password", tampered));
        }

        [Fact]
        public void Argon2_Parameters_MeetOwasp2024Minimums()
        {
            // Constants are private — pin them via reflection so a future contributor
            // dropping the memory/iteration cost fails this gate.
            var t = typeof(RbacService);
            int mem = (int)t.GetField("Argon2MemoryKib", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            int iters = (int)t.GetField("Argon2Iterations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            int saltBytes = (int)t.GetField("Argon2SaltBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            int hashBytes = (int)t.GetField("Argon2HashBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

            Assert.True(mem >= 19_456, $"Argon2MemoryKib={mem} below OWASP 2024 minimum 19,456 KiB");
            Assert.True(iters >= 2, $"Argon2Iterations={iters} below OWASP 2024 minimum 2");
            Assert.True(saltBytes >= 16, $"Argon2SaltBytes={saltBytes} below 128-bit minimum");
            Assert.True(hashBytes >= 32, $"Argon2HashBytes={hashBytes} below 256-bit minimum");
        }

        // ── Instance: AddUser / UpdateUser / RemoveUser / GetUsers ──────

        [Fact]
        public void AddUser_PersistsAndIsRetrievable()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "a@example.com", Role = AppRoles.Operator }, "test-actor");

            // Retrievable in the same instance
            Assert.NotNull(svc.GetUserByEmail("a@example.com"));

            // Persisted: a fresh service instance reads the same data from disk
            var fresh = NewService();
            var loaded = fresh.GetUserByEmail("a@example.com");
            Assert.NotNull(loaded);
            Assert.Equal(AppRoles.Operator, loaded!.Role);
        }

        [Fact]
        public void AddUser_DuplicateEmail_IsRejectedCaseInsensitively()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "dupe@example.com", Role = AppRoles.Admin }, "test-actor");
            svc.AddUser(new RbacUser { Email = "DUPE@example.com", Role = AppRoles.Viewer }, "test-actor");

            var users = svc.GetUsers();
            Assert.Single(users);
            Assert.Equal(AppRoles.Admin, users[0].Role); // First add wins
        }

        [Fact]
        public void GetUserByEmail_IsCaseInsensitive()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "Mixed.Case@Example.com" }, "test-actor");

            Assert.NotNull(svc.GetUserByEmail("mixed.case@example.com"));
            Assert.NotNull(svc.GetUserByEmail("MIXED.CASE@EXAMPLE.COM"));
        }

        [Fact]
        public void UpdateUser_PersistsChanges()
        {
            var svc = NewService();
            var u = new RbacUser { Email = "u@example.com", Role = AppRoles.Viewer };
            svc.AddUser(u, "test-actor");

            u.Role = AppRoles.Admin;
            u.Enabled = false;
            svc.UpdateUser(u, "test-actor");

            var reloaded = NewService().GetUserByEmail("u@example.com");
            Assert.NotNull(reloaded);
            Assert.Equal(AppRoles.Admin, reloaded!.Role);
            Assert.False(reloaded.Enabled);
        }

        [Fact]
        public void RemoveUser_DeletesUser()
        {
            var svc = NewService();
            var u = new RbacUser { Email = "u@example.com" };
            svc.AddUser(u, "test-actor");
            Assert.NotNull(svc.GetUserByEmail("u@example.com"));

            svc.RemoveUser(u.Id, "test-actor");
            Assert.Null(svc.GetUserByEmail("u@example.com"));
            // Persisted removal
            Assert.Null(NewService().GetUserByEmail("u@example.com"));
        }

        [Fact]
        public void GetUsers_ReturnsCopy_NotInternalReference()
        {
            // Mutating the returned list must not mutate the service's internal state.
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "a@example.com" }, "test-actor");

            var users = svc.GetUsers();
            users.Clear();

            Assert.Single(svc.GetUsers());
        }

        // ── RecordLogin: provisioning + denial gates ────────────────────

        [Fact]
        public void RecordLogin_KnownUser_UpdatesLastLogin()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com", Role = AppRoles.Operator }, "test-actor");

            var before = DateTime.UtcNow.AddSeconds(-1);
            var result = svc.RecordLogin("u@example.com", "Updated Name", "google");
            var after = DateTime.UtcNow.AddSeconds(1);

            Assert.NotNull(result);
            Assert.Equal(AppRoles.Operator, result!.Role);
            Assert.InRange(result.LastLogin!.Value, before, after);
            Assert.Equal("Updated Name", result.DisplayName);
        }

        [Fact]
        public void RecordLogin_UnknownUser_RequireExplicitAccess_DeniesAndReturnsNull()
        {
            var svc = NewService(new RbacConfig { RequireExplicitAccess = true });
            var result = svc.RecordLogin("stranger@example.com", "Stranger", "google");
            Assert.Null(result);
            // And the stranger was NOT auto-added.
            Assert.Empty(svc.GetUsers());
        }

        [Fact]
        public void RecordLogin_UnknownUser_OpenSignup_AutoCreatesWithDefaultRole()
        {
            var svc = NewService(new RbacConfig
            {
                RequireExplicitAccess = false,
                DefaultRole = AppRoles.Operator
            });
            var result = svc.RecordLogin("new@example.com", "New User", "microsoft");

            Assert.NotNull(result);
            Assert.Equal(AppRoles.Operator, result!.Role);
            Assert.Equal("microsoft", result.Provider);
            Assert.Single(svc.GetUsers());
        }

        [Fact]
        public void RecordLogin_DisabledUser_DeniesAndReturnsNull()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com", Enabled = false }, "test-actor");

            Assert.Null(svc.RecordLogin("u@example.com", "U", "google"));
        }

        [Fact]
        public void RecordLogin_EmailMatchingIsCaseInsensitive()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com", Role = AppRoles.Admin }, "test-actor");

            var result = svc.RecordLogin("U@EXAMPLE.COM", "U", "google");
            Assert.NotNull(result);
            Assert.Equal(AppRoles.Admin, result!.Role);
        }

        // ── HasRole ─────────────────────────────────────────────────────

        [Fact]
        public void HasRole_ReturnsTrueOnlyForExactRole()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com", Role = AppRoles.Operator }, "test-actor");

            Assert.True(svc.HasRole("u@example.com", AppRoles.Operator));
            Assert.True(svc.HasRole("U@EXAMPLE.COM", "OPERATOR")); // role check itself is case-insensitive
            Assert.False(svc.HasRole("u@example.com", AppRoles.Admin));
            Assert.False(svc.HasRole("nobody@example.com", AppRoles.Operator));
        }

        // ── Local password auth ─────────────────────────────────────────

        [Fact]
        public void SetPassword_ThenValidateLocalLogin_Succeeds()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com", Role = AppRoles.Admin }, "test-actor");
            svc.SetPassword("u@example.com", "correct-pw", "test-actor");

            var user = svc.ValidateLocalLogin("u@example.com", "correct-pw");
            Assert.NotNull(user);
            Assert.Equal(AppRoles.Admin, user!.Role);
        }

        [Fact]
        public void ValidateLocalLogin_WrongPassword_ReturnsNull()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com" }, "test-actor");
            svc.SetPassword("u@example.com", "real-pw", "test-actor");

            Assert.Null(svc.ValidateLocalLogin("u@example.com", "fake-pw"));
        }

        [Fact]
        public void ValidateLocalLogin_DisabledUser_ReturnsNull()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com", Enabled = false }, "test-actor");
            svc.SetPassword("u@example.com", "real-pw", "test-actor");

            Assert.Null(svc.ValidateLocalLogin("u@example.com", "real-pw"));
        }

        [Fact]
        public void ValidateLocalLogin_UnknownEmail_ReturnsNull()
        {
            var svc = NewService();
            Assert.Null(svc.ValidateLocalLogin("nobody@example.com", "any-pw"));
        }

        [Fact]
        public void ValidateLocalLogin_UnknownEmail_StillRunsArgon2_ToPreventTimingEnumeration()
        {
            // Constant-time security property: a miss should not be obviously faster than a hit.
            // We can't easily assert exact equality (CI jitter), but a miss should run an
            // Argon2 verification anyway, so its duration should be in the same order of
            // magnitude as a real verification.
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "real@example.com" }, "test-actor");
            svc.SetPassword("real@example.com", "real-pw", "test-actor");

            // Warm up — first Argon2 call is slower due to JIT / cold caches.
            _ = svc.ValidateLocalLogin("real@example.com", "wrong-pw");
            _ = svc.ValidateLocalLogin("ghost@example.com", "any-pw");

            var realTimes = new long[5];
            var ghostTimes = new long[5];
            for (int i = 0; i < 5; i++)
            {
                var sw = Stopwatch.StartNew();
                svc.ValidateLocalLogin("real@example.com", "wrong-pw");
                sw.Stop();
                realTimes[i] = sw.ElapsedMilliseconds;

                sw = Stopwatch.StartNew();
                svc.ValidateLocalLogin("ghost@example.com", "any-pw");
                sw.Stop();
                ghostTimes[i] = sw.ElapsedMilliseconds;
            }

            // Median to dodge GC pauses.
            Array.Sort(realTimes); Array.Sort(ghostTimes);
            long realMed = realTimes[2];
            long ghostMed = ghostTimes[2];

            // Ghost must take at least 30% of real (i.e. NOT a fast-path early-return).
            // Generous threshold — we're guarding against "fast 0ms miss", not asserting
            // perfect equality which would be CI-flaky.
            Assert.True(ghostMed * 100 >= realMed * 30,
                $"Ghost ({ghostMed}ms) was <30% of real ({realMed}ms) — looks like a timing-leak fast path.");
        }

        [Fact]
        public void SetPassword_EmptyPassword_Throws()
        {
            var svc = NewService();
            svc.AddUser(new RbacUser { Email = "u@example.com" }, "test-actor");
            Assert.ThrowsAny<ArgumentException>(() => svc.SetPassword("u@example.com", "", "test-actor"));
        }

        [Fact]
        public void SetPassword_UnknownUser_DoesNotThrow()
        {
            // Per implementation: logs a warning and returns. Important contract:
            // callers don't have to pre-check existence.
            var svc = NewService();
            svc.SetPassword("nobody@example.com", "anything", "test-actor");
            // No exception; no user created either.
            Assert.Empty(svc.GetUsers());
        }

        // ── UpdateConfig ────────────────────────────────────────────────

        [Fact]
        public void UpdateConfig_FiresOnConfigChangedEvent()
        {
            var svc = NewService();
            var fired = false;
            svc.OnConfigChanged += () => fired = true;

            svc.UpdateConfig(new RbacConfig { Enabled = true }, "test-actor");
            Assert.True(fired);
        }

        [Fact]
        public void UpdateConfig_PersistsToDisk()
        {
            var svc = NewService();
            svc.UpdateConfig(new RbacConfig
            {
                Enabled = true,
                RequireExplicitAccess = false,
                DefaultRole = AppRoles.Operator
            }, "test-actor");

            var fresh = NewService();
            Assert.True(fresh.Config.Enabled);
            Assert.False(fresh.Config.RequireExplicitAccess);
            Assert.Equal(AppRoles.Operator, fresh.Config.DefaultRole);
        }

        [Fact]
        public void UpdateConfig_EncryptsPlainClientSecretsOnSave()
        {
            var svc = NewService();
            svc.UpdateConfig(new RbacConfig
            {
                Google = new OAuthProviderConfig { ClientSecret = "plain-google-secret" },
                Microsoft = new OAuthProviderConfig { ClientSecret = "plain-ms-secret" }
            }, "test-actor");

            // After update, the in-memory secret should be encrypted, not plaintext.
            Assert.NotEqual("plain-google-secret", svc.Config.Google.ClientSecret);
            Assert.NotEqual("plain-ms-secret", svc.Config.Microsoft.ClientSecret);
            Assert.True(SQLTriage.Data.CredentialProtector.IsEncrypted(svc.Config.Google.ClientSecret));
            Assert.True(SQLTriage.Data.CredentialProtector.IsEncrypted(svc.Config.Microsoft.ClientSecret));
        }

        [Fact]
        public void UpdateConfig_DoesNotDoubleEncryptAlreadyEncryptedSecrets()
        {
            var svc = NewService();
            svc.UpdateConfig(new RbacConfig
            {
                Google = new OAuthProviderConfig { ClientSecret = "plain" }
            }, "test-actor");
            var firstCipher = svc.Config.Google.ClientSecret;

            // Round-trip the encrypted blob through UpdateConfig again — should not change.
            svc.UpdateConfig(new RbacConfig
            {
                Google = new OAuthProviderConfig { ClientSecret = firstCipher }
            }, "test-actor");
            Assert.Equal(firstCipher, svc.Config.Google.ClientSecret);
        }

        // ── GetDesktopUserRole ──────────────────────────────────────────

        [Fact]
        public void GetDesktopUserRole_AlwaysReturnsAdmin()
        {
            // WPF mode contract: the local desktop user is always Admin.
            Assert.Equal(AppRoles.Admin, NewService().GetDesktopUserRole());
        }

        // ── Loading missing / corrupt config files ──────────────────────

        [Fact]
        public void Constructor_MissingFiles_LoadsDefaults()
        {
            // Neither file exists → both should fall back to default-constructed objects.
            var svc = NewService();
            Assert.False(svc.Config.Enabled);
            Assert.True(svc.Config.RequireExplicitAccess);
            Assert.Equal(AppRoles.Viewer, svc.Config.DefaultRole);
            Assert.Empty(svc.GetUsers());
        }

        [Fact]
        public void Constructor_CorruptUsersFile_LoadsEmptyListInsteadOfThrowing()
        {
            File.WriteAllText(_usersPath, "{ this is not json ]");
            var svc = NewService();
            Assert.Empty(svc.GetUsers());
        }

        [Fact]
        public void Constructor_CorruptConfigFile_LoadsDefaultsInsteadOfThrowing()
        {
            File.WriteAllText(_configPath, "garbage");
            var svc = NewService();
            Assert.False(svc.Config.Enabled);
        }

        // ── The bootstrap-admin posture, announced (fresh-eyes ruling 2026-09-06) ─────────
        //
        // "Accept and be loud." The state is unchanged — an unconfigured install still serves every
        // caller from this machine as a full administrator, and nothing here refuses that — but it
        // now announces itself in the two channels a headless install has: a WARNING for the
        // operator reading the log, and a chained audit entry for whoever has to establish after the
        // fact how long the install ran that way. The banner half is in
        // BootstrapPostureBannerRenderTests.
        //
        // ⚠ THE COUNT IS THE POINT. Both channels hang off the SAME dedupe key the enforcement
        // report has always used (kind + reasons), so this is once per TRANSITION. Anything per
        // request or per render would bury a real posture change under thousands of identical lines
        // and fill an operator's audit log with the fact that nothing had happened.

        private string AuditDir()
        {
            var dir = Path.Combine(_tempDir, "audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>Every entry the service actually wrote, off disk, through the production writer.</summary>
        private static List<SQLTriage.Data.AuditLogEntry> Entries(SQLTriage.Data.AuditLogService audit, string dir)
        {
            audit.Flush();
            return Directory.GetFiles(dir, "audit-*.jsonl")
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                            .SelectMany(File.ReadAllLines)
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .Select(l => JsonSerializer.Deserialize<SQLTriage.Data.AuditLogEntry>(
                                l, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!)
                            .ToList();
        }

        private static List<SQLTriage.Data.AuditLogEntry> PostureEntries(
            SQLTriage.Data.AuditLogService audit, string dir)
            => Entries(audit, dir)
               .Where(e => e.Message.Contains("bootstrap-admin posture", StringComparison.Ordinal))
               .ToList();

        [Fact]
        public void AnUnconfiguredInstallWarnsOnceAndAuditsOnceAtStartup()
        {
            var dir = AuditDir();
            using var audit = new SQLTriage.Data.AuditLogService(dir, startFlushTimer: false);
            var log = new CapturingLogger();

            var svc = new RbacService(log, _configPath, _usersPath, audit);

            // The precondition, asserted rather than assumed.
            Assert.Equal(RbacService.PostureKind.Off, svc.DescribeEnforcementPosture().Kind);

            var warning = Assert.Single(log.Entries.Where(e => e.Level == LogLevel.Warning
                                                               && e.Message.Contains("[RBAC]", StringComparison.Ordinal)));
            Assert.Contains("switched OFF", warning.Message, StringComparison.Ordinal);
            Assert.Contains("only for connections from this machine", warning.Message, StringComparison.Ordinal);

            var entry = Assert.Single(PostureEntries(audit, dir));
            Assert.Equal(SQLTriage.Data.AuditSeverity.Warning, entry.Severity);
            Assert.Contains("loopback callers are full admin", entry.Message, StringComparison.Ordinal);
            Assert.Contains("startup", entry.Details["Trigger"], StringComparison.Ordinal);
        }

        [Fact]
        public void ReportingTheSamePostureAgainWritesNothingNew()
        {
            var dir = AuditDir();
            using var audit = new SQLTriage.Data.AuditLogService(dir, startFlushTimer: false);
            var log = new CapturingLogger();

            var svc = new RbacService(log, _configPath, _usersPath, audit);
            Assert.Single(PostureEntries(audit, dir));

            // A real re-report path: saving a config that leaves the switch off. The posture has not
            // moved, so neither channel may say anything — this is the assertion that keeps the
            // banner's noisy sibling from becoming a per-save log.
            svc.UpdateConfig(new RbacConfig { Enabled = false }, "test-actor");
            svc.AddUser(new RbacUser
            {
                Email = @"DEDUPE\viewer",
                Provider = AuthProviders.Windows,
                Role = AppRoles.Viewer,
                Enabled = true,
            }, "test-actor");

            Assert.Equal(RbacService.PostureKind.Off, svc.DescribeEnforcementPosture().Kind);
            Assert.Single(PostureEntries(audit, dir));
            Assert.Single(log.Entries.Where(e => e.Level == LogLevel.Warning
                                                 && e.Message.Contains("[RBAC]", StringComparison.Ordinal)));
        }

        [Fact]
        public void ConfiguringAccessControlEndsThePostureWithOneEntry()
        {
            var dir = AuditDir();
            using var audit = new SQLTriage.Data.AuditLogService(dir, startFlushTimer: false);

            var svc = new RbacService(new CapturingLogger(), _configPath, _usersPath, audit);
            svc.AddUser(new RbacUser
            {
                Email = @"BOOTSTRAP\admin",
                Provider = AuthProviders.Windows,
                Role = AppRoles.Admin,
                Enabled = true,
            }, "test-actor");

            svc.UpdateConfig(new RbacConfig
            {
                Enabled = true,
                Windows = new WindowsAuthConfig { Enabled = true },
            }, "test-actor");

            // The precondition for the transition being the one under test.
            Assert.Equal(RbacService.PostureKind.Enforcing, svc.DescribeEnforcementPosture().Kind);

            var entries = PostureEntries(audit, dir);
            Assert.Equal(2, entries.Count);
            Assert.Contains("loopback callers are full admin", entries[0].Message, StringComparison.Ordinal);

            var ended = entries[1];
            Assert.StartsWith("bootstrap-admin posture ended", ended.Message, StringComparison.Ordinal);
            Assert.Equal(SQLTriage.Data.AuditSeverity.Info, ended.Severity);

            // ⚠ The end entry names the posture the install moved TO rather than asserting "access
            // control is now configured". Leaving Off for a DAMAGED config file is not a
            // configuration, and an audit entry that called it one would be the same over-claim the
            // enforcement banner shipped seven rounds running.
            Assert.Contains(svc.DescribeEnforcementPosture().Headline, ended.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void MovingFromOffToLapsedRecordsOneEntryThatDoesNotClaimTheWideOpenWindowEnded()
        {
            var dir = AuditDir();
            using var audit = new SQLTriage.Data.AuditLogService(dir, startFlushTimer: false);

            // No config file: access control is OFF, so the bootstrap-admin posture is active and the
            // "active" entry is written at construction.
            var svc = new RbacService(new CapturingLogger(), _configPath, _usersPath, audit);
            Assert.Equal(RbacService.PostureKind.Off, svc.DescribeEnforcementPosture().Kind);

            // Switch access control ON with NO enabled Admin (no user store was written): enforcing
            // would lock everyone out, so it is NOT enforced. That is Lapsed, and Lapsed still serves
            // every request as though access control were off, so the wide-open window has NOT closed
            // -- it has only changed cause. This is the transition Lane B left with only the
            // Off -> Enforcing case tested.
            svc.UpdateConfig(new RbacConfig
            {
                Enabled = true,
                Windows = new WindowsAuthConfig { Enabled = true },
            }, "test-actor");
            Assert.Equal(RbacService.PostureKind.Lapsed, svc.DescribeEnforcementPosture().Kind);

            var entries = PostureEntries(audit, dir);

            // Once per TRANSITION, not per tick: the "active" entry, then exactly one entry for
            // leaving Off. Never two, never per read.
            Assert.Equal(2, entries.Count);
            Assert.Contains("loopback callers are full admin", entries[0].Message, StringComparison.Ordinal);

            var left = entries[1];

            // ⚠ THE FIX (fold-in MEDIUM 2). The leave-Off entry must NOT say the posture "ended":
            // Lapsed leaves the machine wide-open, so an auditor who read "ended" would believe the
            // exposure was bounded when it was not. It names the un-enforced destination instead.
            Assert.DoesNotContain("posture ended", left.Message, StringComparison.Ordinal);
            Assert.Contains("STILL NOT ENFORCED", left.Message, StringComparison.Ordinal);
            Assert.Contains("has NOT closed", left.Message, StringComparison.Ordinal);

            // ...and it carries the destination's own headline, byte for byte, so the log and the
            // banner read the same claim.
            Assert.Contains(svc.DescribeEnforcementPosture().Headline, left.Message, StringComparison.Ordinal);
        }

        /// <summary>Renders the message template the way a sink would, so assertions see the text an operator sees.</summary>
        private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<RbacService>
        {
            internal List<(LogLevel Level, string Message)> Entries { get; } = new();

            IDisposable? Microsoft.Extensions.Logging.ILogger.BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
