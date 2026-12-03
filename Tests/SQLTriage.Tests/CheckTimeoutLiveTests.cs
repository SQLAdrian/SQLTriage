/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I3 one timeout on a real server (lane bundle-client-reported-sqltriage-bugs, D4), the client's symptom: a configured
    /// limit the check ignored. A check through the real <see cref="CheckExecutionService"/> read path
    /// (ExecuteSingleCheckForTestsAsync, as <see cref="CheckOutcomeLiveSqlTests"/> builds it) honours
    /// <c>QueryTimeoutSeconds</c>: raised to 45 a 35 s check completes, at 30 the same check times out at about 30 s.
    /// READ-ONLY: the check waits and selects constants. Together the two tests wait about 65 s.
    /// </summary>
    public sealed class CheckTimeoutLiveTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
        private const string WaitsThenPasses = "WAITFOR DELAY '00:00:35'; SELECT 'PASS' AS result, N'' AS message, 0 AS [count];";
        private const int ClientTimeoutNumber = -2; // SqlException.Number of a client-side command timeout

        private readonly ITestOutputHelper _out;
        public CheckTimeoutLiveTests(ITestOutputHelper output) => _out = output;

        private static string Cs(string instance, string database) => new SqlConnectionStringBuilder
        {
            DataSource = instance,
            InitialCatalog = database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectTimeout = 10,
            ApplicationName = "SQLTriage-live-test",
        }.ConnectionString;

        private async Task<CheckResult> RunAsync(string instance, int queryTimeoutSeconds)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [CheckTimeout.ConfigKey] = queryTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
                .Build();
            var dir = Path.Combine(Path.GetTempPath(), "check-timeout-live-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var connMgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
                    connectionsFilePath: Path.Combine(dir, "server-connections.json"));
                var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, config);
                using var service = new CheckExecutionService(NullLogger<CheckExecutionService>.Instance, repo, connMgr, config);
                var check = new SqlCheck
                {
                    Id = "SQLT-D4-LIVE", Name = "D4 check timeout live", Severity = "High", SqlQuery = WaitsThenPasses,
                    ExpectedValue = 0, ResultInterpretation = "verdict",
                };

                var sw = Stopwatch.StartNew();
                var r = await service.ExecuteSingleCheckForTestsAsync(check, Cs(instance, "master"), instance);
                sw.Stop();

                _out.WriteLine($"instance={instance} configured={queryTimeoutSeconds} resolved={CheckTimeout.Resolve(config)}");
                _out.WriteLine($"elapsed={sw.ElapsedMilliseconds} ms, DurationMs={r.DurationMs}");
                _out.WriteLine($"Passed={r.Passed} Verdict={r.Verdict} CannotSee={r.CannotSee} SqlErrorNumber={r.SqlErrorNumber}");
                _out.WriteLine($"Message={r.Message}");
                _out.WriteLine($"ErrorMessage={r.ErrorMessage}");
                return r;
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [LiveFact(InstanceVar)]
        public async Task A_configured_45_s_limit_lets_a_35_s_check_complete()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var r = await RunAsync(instance, 45);

            r.ErrorMessage.Should().BeNull("35 s is inside the configured 45 s, so the check must not time out at the old fixed 30");
            r.Passed.Should().BeTrue();
            r.Verdict.Should().Be("PASS");
            r.DurationMs.Should().BeInRange(34_500, 44_999, "the check really waited its 35 s and ended inside the 45 s limit");
        }

        [LiveFact(InstanceVar)]
        public async Task A_configured_30_s_limit_times_the_same_check_out_at_about_30_s()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var r = await RunAsync(instance, 30);

            r.Passed.Should().BeFalse("35 s is past the configured 30 s");
            r.SqlErrorNumber.Should().Be(ClientTimeoutNumber, "the failure is the command timeout, not some other error");
            r.ErrorMessage.Should().NotBeNullOrEmpty();
            // GAP-1: W65 tip.trx showed "SQLTriage could not reach the server." here.
            r.ErrorMessage.Should().Contain("timed out").And.NotContain("could not reach").And.Contain("Query Timeout on the Settings page");
            // Upper bound is loose: the client may spend up to 5 s on the attention after the timer fires. Number -2 is the
            // proof it timed out; this only says it was the 30 s limit and not a later one.
            r.DurationMs.Should().BeInRange(29_000, 38_000, "the timeout fires at the configured 30 s");
        }
    }
}
