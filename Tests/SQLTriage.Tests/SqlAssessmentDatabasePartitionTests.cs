/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-spec-dev-assessment-and-remsafe (member E), 2026-11-11 ──
//
// INVARIANT PINNED HERE (no SQL): every non-system database on the server is either assessed by the Microsoft SQL
// Assessment run or carries exactly one not-run row that names it and says why; no database is dropped by a status
// comparison (SqlAssessmentService.DatabaseSkipReason, SqlAssessmentService.PartitionDatabases). Before this lane the
// enumeration kept only databases whose [Flags] status EQUALLED Normal, so an auto-closed (513) or standby (65)
// database was dropped silently, as were the offline and recovering ones. The status values are SMO's DatabaseStatus
// bits (Normal=1, Restoring=2, RecoveryPending=4, Recovering=8, Suspect=16, Offline=32, Inaccessible=62, Standby=64,
// Shutdown=128, EmergencyMode=256, AutoClosed=512). The live twin is AssessmentSkippedDatabaseLiveTests (armed).

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.Management.Smo;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public class SqlAssessmentDatabasePartitionTests
{
    [Theory]
    [InlineData(1)]     // Normal
    [InlineData(513)]   // Normal | AutoClosed
    [InlineData(65)]    // Normal | Standby
    public void A_readable_database_is_assessed(int status)
    {
        SqlAssessmentService.DatabaseSkipReason((DatabaseStatus)status, isAccessible: true).Should().BeNull();
    }

    [Theory]
    [InlineData(32, SqlAssessmentService.DatabaseOfflineReason)]
    [InlineData(544, SqlAssessmentService.DatabaseOfflineReason)]          // Offline | AutoClosed
    [InlineData(16, SqlAssessmentService.DatabaseSuspectReason)]
    [InlineData(256, SqlAssessmentService.DatabaseEmergencyReason)]
    [InlineData(4, SqlAssessmentService.DatabaseRecoveryPendingReason)]
    [InlineData(8, SqlAssessmentService.DatabaseRecoveringReason)]
    [InlineData(2, SqlAssessmentService.DatabaseRestoringReason)]
    [InlineData(128, SqlAssessmentService.DatabaseShutdownReason)]
    [InlineData(62, SqlAssessmentService.DatabaseOfflineReason)]           // several state flags: first on the ladder
    [InlineData(0, SqlAssessmentService.DatabaseNotOnlineReason)]          // no Normal flag, no state flag: fail closed
    [InlineData(64, SqlAssessmentService.DatabaseNotOnlineReason)]
    [InlineData(512, SqlAssessmentService.DatabaseNotOnlineReason)]
    public void A_database_in_a_bad_state_names_that_state(int status, string expected)
    {
        SqlAssessmentService.DatabaseSkipReason((DatabaseStatus)status, isAccessible: true).Should().Be(expected);
    }

    [Theory]
    [InlineData(1, SqlAssessmentService.DatabaseNoAccessReason)]           // online, the login cannot open it
    [InlineData(32, SqlAssessmentService.DatabaseOfflineReason)]           // bad state and not accessible: state wins
    public void An_online_database_the_login_cannot_open_is_not_run(int status, string expected)
    {
        SqlAssessmentService.DatabaseSkipReason((DatabaseStatus)status, isAccessible: false).Should().Be(expected);
    }

    [Fact]
    public void Every_non_system_database_lands_in_exactly_one_list()
    {
        var userShapes = new (int Status, bool Accessible)[]
        {
            (1, true), (513, true), (65, true),
            (32, true), (544, true), (16, true), (256, true), (4, true), (8, true), (2, true), (128, true),
            (62, true), (0, true), (64, true), (512, true),
            (1, false), (32, false),
        };
        var input = new List<(string Name, bool IsSystemObject, DatabaseStatus Status, bool IsAccessible)>();
        for (var i = 0; i < userShapes.Length; i++)
            input.Add(($"user{i}_{userShapes[i].Status}", false, (DatabaseStatus)userShapes[i].Status, userShapes[i].Accessible));
        var systemNames = new[] { "master", "model", "msdb", "tempdb" };
        input.Add((systemNames[0], true, DatabaseStatus.Normal, true));
        input.Add((systemNames[1], true, DatabaseStatus.Offline, true));
        input.Add((systemNames[2], true, DatabaseStatus.Normal, false));
        input.Add((systemNames[3], true, DatabaseStatus.Normal | DatabaseStatus.AutoClosed, true));

        var (assess, notRun) = SqlAssessmentService.PartitionDatabases(input);
        var notRunNames = notRun.Select(n => n.Database).ToList();

        (assess.Count + notRun.Count).Should().Be(userShapes.Length, "every non-system database lands in a list");
        assess.Intersect(notRunNames).Should().BeEmpty("no database lands in both lists");
        assess.Concat(notRunNames).Should().OnlyHaveUniqueItems("no database lands twice");
        assess.Concat(notRunNames).Should().NotContain(systemNames, "a system database lands in neither list");

        assess.Should().BeEquivalentTo(new[] { "user0_1", "user1_513", "user2_65" });
        foreach (var n in notRun)
        {
            n.NotRunReason.Should().NotBeNullOrEmpty($"{n.Database} is not run and says why");
            n.Results.Should().BeEmpty();
        }
    }
}
