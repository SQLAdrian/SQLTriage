/* In the name of God, the Merciful, the Compassionate */

// ── The Extended Events session list is never a clean "no sessions" for a login without VIEW SERVER STATE ──
//
// INVARIANT (critic B3-C1, lane gemini-tables-build batch 3, item clean-claim-pages-guard-remainder): every page that
// prints the empty session list prints it only through CleanClaimGuard (CleanClaimKind.XeSessionsNone) with the VIEW
// SERVER STATE bit read in the same batch. SQL Server returns NO rows and no error from sys.server_event_sessions to a
// login without that permission (measured, B3-D10), so without the bit the page says it cannot see.
// Unit and wiring facts: CleanClaimBatchThreeTests. This class is the LIVE arm: armed only by the packet step
// bw-clean-claim-xe-live.ps1 (meta evidence/gemini-tables-build-2026-11-04/batch3/box/), which creates two temporary SQL
// logins, passes their names and passwords in these environment variables only, runs this class, and drops them.
// Never list it in a lane-check class list: unarmed it only SKIPS.
//
// INVOCATION: XE_VSS_LIVE_INSTANCES = ".\NEW2022" (or ";"-separated); XE_VSS_LIVE_PLAIN_USER/_PWD = a login with no grant;
// XE_VSS_LIVE_VSS_USER/_PWD = a login with GRANT VIEW SERVER STATE.

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class XeSessionsServerStateLiveTests
{
    private const string InstancesVar = "XE_VSS_LIVE_INSTANCES";
    private const string PlainUserVar = "XE_VSS_LIVE_PLAIN_USER", PlainPwdVar = "XE_VSS_LIVE_PLAIN_PWD";
    private const string VssUserVar = "XE_VSS_LIVE_VSS_USER", VssPwdVar = "XE_VSS_LIVE_VSS_PWD";
    private const string Reason = "the monitoring login lacks VIEW SERVER STATE";
    private const string CannotSee =
        "Cannot see - the Extended Events session list could not be read: the monitoring login lacks VIEW SERVER STATE. This is not a clean result.";

    // Permission refusals (300 VIEW SERVER STATE denied, 297 no permission, 229 object permission denied).
    private static readonly int[] RefusalNumbers = { 300, 297, 229 };

    private readonly ITestOutputHelper _out;
    public XeSessionsServerStateLiveTests(ITestOutputHelper output) => _out = output;

    private static string Env(string v) => LiveFactAttribute.RequireArmed(v);
    private static string[] Instances() => Env(InstancesVar).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Cs(string server, string userVar, string pwdVar) => new SqlConnectionStringBuilder
    {
        DataSource = server,
        InitialCatalog = "master",
        UserID = Env(userVar),
        Password = Env(pwdVar),
        TrustServerCertificate = true,
        ConnectTimeout = 5,
        Pooling = false,
    }.ConnectionString;

    // GetAllSessionsAsync and GetSessionsAsync read only the connection string they are given.
    private static XEventService Service() => new(NullLogger<XEventService>.Instance, null!);

    [LiveFact(InstancesVar, PlainUserVar, PlainPwdVar)]
    public async Task A_login_without_view_server_state_never_gets_a_clean_no_sessions()
    {
        foreach (var server in Instances())
        {
            var cs = Cs(server, PlainUserVar, PlainPwdVar);
            foreach (var reader in new[] { "GetAllSessionsAsync", "GetSessionsAsync" })
            {
                try
                {
                    var (count, held) = reader == "GetAllSessionsAsync"
                        ? Shape(await Service().GetAllSessionsAsync(cs))
                        : Shape(await Service().GetSessionsAsync(cs));
                    var claim = CleanClaimGuard.Render(CleanClaimKind.XeSessionsNone, held, Reason);
                    _out.WriteLine($"PLAIN {server} {reader}: sessions={count} vss={(held ? 1 : 0)} page={(count == 0 ? claim.Text : "(list)")}");
                    Assert.False(held, $"{server} {reader}: the plain login read VIEW SERVER STATE = 1");
                    Assert.Equal(0, count);
                    Assert.False(claim.Clean);
                    Assert.Equal(CannotSee, claim.Text);
                }
                catch (InvalidOperationException ex) when (ex.InnerException is SqlException sql && RefusalNumbers.Contains(sql.Number))
                {
                    // The other branch the critic named: sys.dm_xe_sessions REFUSES, so the read throws and the page shows
                    // its failure state (AlertingConfig: no list; XEvents: SessionLoadError). Not a clean claim either way.
                    // Any other failure (a login that cannot connect: 18456) is NOT caught, so it fails the test.
                    _out.WriteLine($"PLAIN {server} {reader}: REFUSED Msg {sql.Number}: {sql.Message}");
                }
            }
        }
    }

    [LiveFact(InstancesVar, VssUserVar, VssPwdVar)]
    public async Task A_login_with_view_server_state_lists_the_sessions_and_holds_the_bit()
    {
        foreach (var server in Instances())
        {
            var cs = Cs(server, VssUserVar, VssPwdVar);
            var (all, allHeld) = Shape(await Service().GetAllSessionsAsync(cs));
            var (running, runningHeld) = Shape(await Service().GetSessionsAsync(cs));
            _out.WriteLine($"VSS {server}: GetAllSessionsAsync sessions={all} vss={(allHeld ? 1 : 0)}; GetSessionsAsync sessions={running} vss={(runningHeld ? 1 : 0)}");
            Assert.True(allHeld, server);
            Assert.True(runningHeld, server);
            Assert.True(all > 0, $"{server}: a login with VIEW SERVER STATE listed no session (system_health ships on every instance)");
        }
    }

    private static (int Count, bool Held) Shape<T>(XeSessionList<T> list) => (list.Count, list.ViewServerStateHeld);
}
