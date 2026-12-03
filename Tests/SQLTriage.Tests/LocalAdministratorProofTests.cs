/* In the name of God, the Merciful, the Compassionate */

// ── INV-8h: the local-administrator proof reads TokenGroups, deny-only rows included ───────────────
//
// Lane service-first-u8-stage4, stage 4a (C12). Table 3.2 (ContainsAdministrators), MayMint, the
// stamped-identity reader, and a smoke test that the P/Invoke read of THIS process's token agrees with
// an independent read of the same token (whoami /groups). The smoke asserts agreement, never this
// box's membership.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class LocalAdministratorProofTests
    {
        private readonly ITestOutputHelper _out;
        public LocalAdministratorProofTests(ITestOutputHelper output) => _out = output;

        private const string Admins = "S-1-5-32-544";

        /// <summary>Brief section 3.2, row for row.</summary>
        public static IEnumerable<object[]> Table3_2() => new[]
        {
            new object[] { "empty", Array.Empty<(string, uint)>(), false },
            new object[] { "544 enabled 0x7", new[] { (Admins, 0x7u) }, true },
            new object[] { "544 deny-only 0x10 (UAC-filtered admin)", new[] { (Admins, 0x10u) }, true },
            new object[] { "544 attributes 0", new[] { (Admins, 0x0u) }, true },
            new object[] { "S-1-5-114 deny-only only", new[] { ("S-1-5-114", 0x10u) }, false },
            new object[] { "Users only", new[] { ("S-1-5-32-545", 0x7u) }, false },
            new object[] { "prefix trap 5440", new[] { ("S-1-5-32-5440", 0x7u) }, false },
            new object[] { "lower case (ordinal; Windows renders SIDs upper-case)", new[] { ("s-1-5-32-544", 0x7u) }, false },
            new object[] { "mixed list with 544 anywhere", new[] { ("S-1-1-0", 0x7u), ("S-1-5-32-545", 0x7u), (Admins, 0x10u), ("S-1-5-11", 0x7u) }, true },
        };

        [Theory]
        [MemberData(nameof(Table3_2))]
        public void ContainsAdministrators_matches_the_table(string row, (string, uint)[] groups, bool expected)
            => Assert.True(expected == LocalAdministratorProof.ContainsAdministrators(groups), row);

        [Fact]
        public void MayMint_matches_the_table()
        {
            Assert.False(LocalAdministratorProof.MayMint(loopback: false, isMember: false));
            Assert.False(LocalAdministratorProof.MayMint(loopback: false, isMember: true));
            Assert.False(LocalAdministratorProof.MayMint(loopback: true, isMember: false));
            Assert.True(LocalAdministratorProof.MayMint(loopback: true, isMember: true));
        }

        [Fact]
        public void FromPrincipal_counts_only_the_stamped_identity()
        {
            Assert.False(LocalAdministratorProof.FromPrincipal(null));

            var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
            Assert.False(LocalAdministratorProof.FromPrincipal(anonymous));

            var stamped = new ClaimsPrincipal(new ClaimsIdentity());
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "_sqlt_proofstamp_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var rbac = new RbacService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RbacService>.Instance,
                    System.IO.Path.Combine(dir, "rbac-config.json"), System.IO.Path.Combine(dir, "rbac-users.json"));
                // I3 (2d): the stamp is built from a proof the shipped builder issued.
                stamped.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-1-2-3-500", rbac)));
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
            }
            Assert.True(LocalAdministratorProof.FromPrincipal(stamped));
            Assert.False(stamped.Identity!.IsAuthenticated);   // the stamp never signs anyone in
            // I3 (5a): the stamp never carries the proof's PrimarySid, only the two private sign-out claims.
            Assert.Null(stamped.FindFirst(ClaimTypes.PrimarySid));
            Assert.Null(stamped.FindFirst(SqlTriageAuthClaims.SignOutGeneration));
            Assert.Equal("sid:S-1-5-21-1-2-3-500", stamped.FindFirst(SqlTriageAuthClaims.ProofSignOutKey)?.Value);
            Assert.NotNull(stamped.FindFirst(SqlTriageAuthClaims.ProofSignOutGeneration));

            // The claim on an AUTHENTICATED identity (what a session cookie would be) does not count.
            var onSession = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(SqlTriageAuthClaims.LocalAdministrator, "true") }, "Cookies") { Label = LocalAdministratorProof.StampLabel });
            Assert.False(LocalAdministratorProof.FromPrincipal(onSession));

            // The claim without the label does not count, nor the label without the claim.
            var unlabelled = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.LocalAdministrator, "true") }));
            Assert.False(LocalAdministratorProof.FromPrincipal(unlabelled));
            var claimless = new ClaimsPrincipal(new ClaimsIdentity { Label = LocalAdministratorProof.StampLabel });
            Assert.False(LocalAdministratorProof.FromPrincipal(claimless));

            var falseClaim = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.LocalAdministrator, "false") }) { Label = LocalAdministratorProof.StampLabel });
            Assert.False(LocalAdministratorProof.FromPrincipal(falseClaim));
        }

        /// <summary>
        /// SMOKE: the P/Invoke read of this process's token and an independent read of the same token
        /// (<c>whoami /groups</c>) agree on 544. Asserts agreement only, never this box's membership.
        /// </summary>
        [Fact]
        public void IsMember_agrees_with_an_independent_read_of_the_current_token()
        {
            if (!OperatingSystem.IsWindows()) return;

            using var current = WindowsIdentity.GetCurrent();
            var reading = LocalAdministratorProof.Read(current);
            Assert.Null(reading.Error);
            var rows = LocalAdministratorProof.ReadTokenGroups(current.AccessToken);
            Assert.NotEmpty(rows);

            var whoami = WhoamiGroupSids();
            _out.WriteLine($"P/Invoke: member={reading.IsMember} attrs={reading.Attributes?.ToString("X") ?? "none"} rows={rows.Count}; whoami SIDs={whoami.Count}");

            var independent = LocalAdministratorProof.ContainsAdministrators(whoami.Select(s => (s, 0u)));
            Assert.Equal(independent, reading.IsMember);
            Assert.Equal(independent, LocalAdministratorProof.IsMember(current));
        }

        /// <summary>
        /// Fix-1, gate G1-03 (mutation GM05): the read fails CLOSED. A disposed identity's token handle is
        /// closed, so the TokenGroups read throws inside Read; the reading must say "not a member", carry
        /// no attributes, and carry the error for the proof log line. Holds whatever this box's membership.
        /// </summary>
        [Fact]
        public void A_token_that_cannot_be_read_is_not_a_member()
        {
            if (!OperatingSystem.IsWindows()) return;

            var disposed = WindowsIdentity.GetCurrent();
            disposed.Dispose();

            var reading = LocalAdministratorProof.Read(disposed);
            _out.WriteLine($"disposed identity: member={reading.IsMember} attrs={reading.Attributes?.ToString("X") ?? "none"} error={reading.Error ?? "(null)"}");

            Assert.False(reading.IsMember);
            Assert.Null(reading.Attributes);
            Assert.False(string.IsNullOrEmpty(reading.Error), "a failed read must carry its error for the proof log line");
            Assert.False(LocalAdministratorProof.IsMember(disposed));
        }

        private static List<string> WhoamiGroupSids()
        {
            var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "whoami.exe"), "/groups /fo csv /nh")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var text = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(30), "whoami").Stdout;

            var sids = new List<string>();
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // "Group Name","Type","SID","Attributes"
                var cols = line.Split("\",\"");
                if (cols.Length >= 3) sids.Add(cols[2].Trim('"', '\r', ' '));
            }
            Assert.NotEmpty(sids);
            return sids;
        }
    }
}
