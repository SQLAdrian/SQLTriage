/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The pool as a CONCURRENCY GATE (lane bundle-alert-round-trips, member R, critic C9): the per-server cap, the global
    /// cap, the wait for a return, the <see cref="TimeoutException"/> when nothing comes back, and the slot release on
    /// return and on a failed open. No server: <see cref="SqlConnectionPoolService.OpenOverrideForTests"/> stands in for the
    /// open alone, so every line of the slot logic runs for real. The session reset itself (now SqlClient's) is proved live
    /// by <c>SqlConnectionPoolNativeResetLiveTests</c>.
    ///
    /// <para>Until this lane the only saturation test here was <c>[Fact(Skip = ...)]</c>, so nothing that ran could catch a
    /// broken cap, wait or release.</para>
    /// </summary>
    public class SqlConnectionPoolServiceTests : IDisposable
    {
        private const string A = "Server=a;Database=master;Trusted_Connection=True;";
        private const string B = "Server=b;Database=master;Trusted_Connection=True;";
        private readonly List<SqlConnectionPoolService> _made = new();

        private SqlConnectionPoolService Pool(int perServer = 1, int global = 100, int timeoutSeconds = 1, Func<string, CancellationToken, Task<IDbConnection>>? open = null)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionPool:MaxPerServer"] = perServer.ToString(),
                    ["ConnectionPool:MaxGlobal"] = global.ToString(),
                    ["ConnectionPool:TimeoutSeconds"] = timeoutSeconds.ToString(),
                })
                .Build();
            var svc = new SqlConnectionPoolService(config, NullLogger<SqlConnectionPoolService>.Instance)
            {
                OpenOverrideForTests = open ?? ((cs, _) => Task.FromResult<IDbConnection>(new FakeConnection(cs))),
            };
            _made.Add(svc);
            return svc;
        }

        public void Dispose()
        {
            foreach (var s in _made) { try { s.Dispose(); } catch { /* test cleanup; ignore */ } }
        }

        /// <summary>A connection that records whether it was disposed (closed back to SqlClient's pool, in production).</summary>
        private sealed class FakeConnection : IDbConnection
        {
            public FakeConnection(string cs) => ConnectionString = cs;
            public bool Disposed { get; private set; }
            public string ConnectionString { get; set; }
            public int ConnectionTimeout => 0;
            public string Database => "master";
            public ConnectionState State => Disposed ? ConnectionState.Closed : ConnectionState.Open;
            public IDbTransaction BeginTransaction() => throw new NotSupportedException();
            public IDbTransaction BeginTransaction(IsolationLevel il) => throw new NotSupportedException();
            public void ChangeDatabase(string databaseName) => throw new NotSupportedException();
            public void Close() => Disposed = true;
            public IDbCommand CreateCommand() => throw new NotSupportedException("the pool must issue no command of its own");
            public void Open() { }
            public void Dispose() => Disposed = true;
        }

        [Fact]
        public async Task A_rent_holds_one_slot_and_a_return_releases_it_and_closes_the_connection()
        {
            var svc = Pool(perServer: 2);
            var c = await svc.GetConnectionAsync(A);
            Assert.Equal(1, svc.TotalActiveConnections);
            Assert.Equal(1, svc.ActiveCountForServer(A));
            Assert.Equal(0, svc.ActiveCountForServer(B));

            svc.ReturnConnection(c, A);

            Assert.True(((FakeConnection)c).Disposed, "a return must CLOSE the connection (SqlClient's pool resets it on the next open)");
            Assert.Equal(0, svc.TotalActiveConnections);
            Assert.Equal(0, svc.ActiveCountForServer(A));
        }

        [Fact]
        public async Task At_the_per_server_cap_a_second_rent_waits_and_gets_the_slot_when_the_first_is_returned()
        {
            var svc = Pool(perServer: 1, timeoutSeconds: 10);
            var first = await svc.GetConnectionAsync(A);

            var second = svc.GetConnectionAsync(A);
            await Task.Delay(300);
            Assert.False(second.IsCompleted, "the second rent must WAIT while the per-server cap is held");
            Assert.Equal(1, svc.ActiveCountForServer(A));

            svc.ReturnConnection(first, A);
            var got = await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotSame(first, got);
            Assert.Equal(1, svc.ActiveCountForServer(A));
            Assert.Equal(1, svc.TotalActiveConnections);

            svc.ReturnConnection(got, A);
            Assert.Equal(0, svc.TotalActiveConnections);
        }

        [Fact]
        public async Task At_the_cap_with_no_return_a_rent_throws_TimeoutException_after_the_configured_wait()
        {
            var svc = Pool(perServer: 1, timeoutSeconds: 1);
            var first = await svc.GetConnectionAsync(A);

            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() => svc.GetConnectionAsync(A, CancellationToken.None));
            sw.Stop();
            Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(900), "the rent must wait the configured second first; waited " + sw.ElapsedMilliseconds + " ms");
            Assert.Equal(1, svc.TotalActiveConnections);   // the timed-out rent took no slot

            svc.ReturnConnection(first, A);
            Assert.Equal(0, svc.TotalActiveConnections);
        }

        [Fact]
        public async Task The_per_server_cap_is_per_server()
        {
            var svc = Pool(perServer: 1);
            var a = await svc.GetConnectionAsync(A);
            var b = await svc.GetConnectionAsync(B).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, svc.TotalActiveConnections);
            svc.ReturnConnection(a, A);
            svc.ReturnConnection(b, B);
            Assert.Equal(0, svc.TotalActiveConnections);
        }

        [Fact]
        public async Task At_the_global_cap_a_rent_for_another_server_waits_too()
        {
            var svc = Pool(perServer: 5, global: 1, timeoutSeconds: 1);
            var a = await svc.GetConnectionAsync(A);
            await Assert.ThrowsAsync<TimeoutException>(() => svc.GetConnectionAsync(B));
            svc.ReturnConnection(a, A);
            var b = await svc.GetConnectionAsync(B).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, svc.TotalActiveConnections);
            svc.ReturnConnection(b, B);
        }

        [Fact]
        public async Task A_failed_open_releases_its_slot()
        {
            var svc = Pool(perServer: 1, open: (_, _) => Task.FromException<IDbConnection>(new InvalidOperationException("open failed")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.GetConnectionAsync(A));
            Assert.Equal(0, svc.TotalActiveConnections);
            Assert.Equal(0, svc.ActiveCountForServer(A));
        }

        // ── Counter-accounting regressions (kept from before the lane) ─────────────────────────────────
        // These guard the bug class where the global counter drifts upward on dispose/failed-return paths
        // until the pool permanently wedges at MaxGlobal ("[POOL] total active:100").

        [Fact]
        public void NewPool_HasZeroActiveConnections()
        {
            var svc = Pool();
            Assert.Equal(0, svc.TotalActiveConnections);
            Assert.Equal(0, svc.ActiveCountForServer(A));
        }

        [Fact]
        public void ReturnConnection_ClosedConnection_DoesNotDriveCounterNegative()
        {
            // A connection the pool never counted, returned: the release must clamp at zero, never go negative,
            // or the cap arithmetic silently corrupts and the pool can over- or under-count slots.
            var svc = Pool();
            using var closed = new SqlConnection(A);

            svc.ReturnConnection(closed, A);

            Assert.Equal(0, svc.TotalActiveConnections);
            Assert.Equal(0, svc.ActiveCountForServer(A));
        }

        [Fact]
        public void ReturnConnection_NullConnection_IsNoOp()
        {
            var svc = Pool();
            svc.ReturnConnection(null!, A);
            Assert.Equal(0, svc.TotalActiveConnections);
        }
    }
}
