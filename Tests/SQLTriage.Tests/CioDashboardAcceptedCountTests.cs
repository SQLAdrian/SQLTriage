/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Regression and shape-table tests for member m2 (INV-2): CIO critical counts and Top Risks
    /// exclude client-accepted findings through <see cref="CioRiskFilter"/>, and persisted history rows
    /// loaded via <see cref="GovernanceHistoryService.LoadLatestCheckResults"/> carry
    /// <see cref="CheckResult.InstanceName"/> so <see cref="CheckExecutionService.AnnotateAcceptances"/>
    /// stamps acceptances on persisted rows too.
    /// </summary>
    public sealed class CioDashboardAcceptedCountTests : IDisposable
    {
        private readonly string _tempDir;

        public CioDashboardAcceptedCountTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "cio-accept-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
        }

        private static CheckResult Row(
            string checkId,
            string severity,
            bool passed,
            bool isAccepted = false,
            string? verdict = null,
            string message = "detail",
            string instance = "SRV1") => new()
        {
            CheckId = checkId,
            CheckName = checkId,
            Category = "Reliability",
            Severity = severity,
            Passed = passed,
            IsAccepted = isAccepted,
            Verdict = verdict,
            Message = message,
            InstanceName = instance,
        };

        [Fact]
        public void CioRiskFilter_ExcludesAcceptedPassedSkipInfoWarn_AndCountsOpenFindingsOnly()
        {
            var openCritical = Row("CHK-CRIT-OPEN", "Critical", passed: false);
            var openErrorHighSev = Row("CHK-ERR-OPEN", "Error", passed: false);
            var openHigh = Row("CHK-HIGH-OPEN", "High", passed: false);
            var acceptedCritical = Row("CHK-CRIT-ACC", "Critical", passed: false, isAccepted: true);
            var acceptedHigh = Row("CHK-HIGH-ACC", "High", passed: false, isAccepted: true);
            var passedCritical = Row("CHK-PASS", "Critical", passed: true);
            var skipRow = Row("CHK-SKIP", "Critical", passed: false, verdict: "SKIP", message: "SKIP - not applicable");
            var infoRow = Row("CHK-INFO", "Info", passed: false, verdict: "INFO");
            var warnRow = Row("CHK-WARN", "Warning", passed: false, verdict: "WARN");

            var all = new[]
            {
                openCritical,
                openErrorHighSev,
                openHigh,
                acceptedCritical,
                acceptedHigh,
                passedCritical,
                skipRow,
                infoRow,
                warnRow,
            };

            Assert.Equal(2, CioRiskFilter.CountOpenCritical(all));

            var topRisks = CioRiskFilter.SelectTopRisks(all, 10);
            Assert.Equal(3, topRisks.Count);
            Assert.DoesNotContain(topRisks, r => r.IsAccepted);
            Assert.DoesNotContain(topRisks, r => r.Passed);
            Assert.DoesNotContain(topRisks, r => !CheckClassification.IsScorable(r));
            Assert.Equal("CHK-CRIT-OPEN", topRisks[0].CheckId);
            Assert.Equal("CHK-HIGH-OPEN", topRisks[1].CheckId);
            Assert.Equal("CHK-ERR-OPEN", topRisks[2].CheckId);
        }

        [Fact]
        public async Task LoadLatestCheckResults_SetsInstanceName_SoAnnotateAcceptancesExcludesAcceptedPersistedRows()
        {
            using var history = new GovernanceHistoryService(
                NullLogger<GovernanceHistoryService>.Instance,
                retentionDays: 30,
                dbDir: _tempDir);

            history.RecordCheckResult("SRV1", Row("CHK-PERSIST-ACC", "Critical", passed: false, instance: ""));
            history.RecordCheckResult("SRV1", Row("CHK-PERSIST-OPEN", "Critical", passed: false, instance: ""));

            var persistedRead = history.LoadLatestCheckResults("SRV1", daysBack: 7);
            Assert.Null(persistedRead.NoteText);
            var persisted = persistedRead.Value;
            Assert.Equal(2, persisted.Count);
            Assert.All(persisted, r => Assert.Equal("SRV1", r.InstanceName));

            using var accepted = new AcceptedFindingsService(
                NullLogger<AcceptedFindingsService>.Instance,
                audit: null,
                dbPath: Path.Combine(_tempDir, "check-baselines.db"));
            await accepted.Accept("SRV1", "CHK-PERSIST-ACC", "Approved exception for test", "test");

            var config = new ConfigurationBuilder().Build();
            var connMgr = new ServerConnectionManager(
                NullLogger<ServerConnectionManager>.Instance,
                seats: null,
                connectionsFilePath: Path.Combine(_tempDir, "server-connections.json"));
            var checkRepo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, config);
            using var executor = new CheckExecutionService(
                NullLogger<CheckExecutionService>.Instance,
                checkRepo,
                connMgr,
                config,
                acceptedFindings: accepted);

            executor.AnnotateAcceptances(persisted);

            var accRow = persisted.Single(r => r.CheckId == "CHK-PERSIST-ACC");
            var openRow = persisted.Single(r => r.CheckId == "CHK-PERSIST-OPEN");
            Assert.True(accRow.IsAccepted);
            Assert.False(openRow.IsAccepted);

            Assert.Equal(1, CioRiskFilter.CountOpenCritical(persisted));
            var risks = CioRiskFilter.SelectTopRisks(persisted, 10);
            Assert.Single(risks);
            Assert.Equal("CHK-PERSIST-OPEN", risks[0].CheckId);
        }
    }
}
