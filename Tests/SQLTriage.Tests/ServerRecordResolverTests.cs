/* In the name of God, the Merciful, the Compassionate */

// ── A multi-server record acts on the server it was asked for, 2026-11-04 ──────────────────────────
//
// Lane gemini-tables-build batch 2, item multi-server-record-acts-on-first-server (findings C3-H1, C3-M3,
// C3-L1). INVARIANT: code that resolves a server from a multi-server connection record acts on the server
// it was asked for, or refuses with a sentence; it never silently takes the first. The rule is
// ServerRecordResolver; the IL census is SHAPE 4 of ServerListConnectionCensusTests.
//
// SHAPES (from the item's shape table, rows 1-9). Every requested value here is one a real producer sends:
// the Remediation page, Agent Job Guard, Agent Job Sync and the batch driver all send a SERVER NAME taken
// from GetServerList() (so in the list's own spelling, or the selector's), and no producer read sends a
// record id (row 7, read, not run); the id rows pin what the resolver does if one ever does. The two-server
// record is ".\OLD2017\n.\NEW2022", the brief's own fixture (ServerAddress.SplitList splits on newline).
// Nothing here connects: a connection string is built and parsed, never opened.

using System;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public class ServerRecordResolverTests
    {
        private const string Old = @".\OLD2017";
        private const string New = @".\NEW2022";

        private static ServerConnection Record(string id, string serverNames) => new()
        {
            Id = id,
            ServerNames = serverNames,
            UseWindowsAuthentication = true,
            TrustServerCertificate = true,
            IsEnabled = true,
        };

        private static ServerCertificateTrustTests.FakeConnections Manager(params ServerConnection[] records) => new(records);

        private static ServerConnection TwoServer() => Record("pair", Old + "\n" + New);

        // ── The rule ───────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void The_second_server_of_a_two_server_record_resolves_to_itself_not_the_first()
        {
            var record = TwoServer();
            var r = ServerRecordResolver.Resolve(Manager(record), New);
            Assert.Null(r.Refusal);
            Assert.Equal(New, r.Target!.Server);
            Assert.Same(record, r.Target.Record);
        }

        [Fact]
        public void The_first_server_still_resolves_to_itself()
        {
            Assert.Equal(Old, ServerRecordResolver.Resolve(Manager(TwoServer()), Old).Target!.Server);
        }

        [Fact]
        public void A_name_in_another_case_resolves_to_the_records_own_spelling()
        {
            Assert.Equal(New, ServerRecordResolver.Resolve(Manager(TwoServer()), @".\new2022").Target!.Server);
        }

        [Fact]
        public void A_name_with_a_port_is_matched_whole_and_keeps_the_port()
        {
            var record = Record("ported", "host-a\\inst,1433\nhost-b\\inst,1444");
            Assert.Equal("host-b\\inst,1444", ServerRecordResolver.Resolve(Manager(record), "host-b\\inst,1444").Target!.Server);
            Assert.Null(ServerRecordResolver.Resolve(Manager(record), "host-b\\inst").Target);
        }

        [Fact]
        public void A_name_listed_by_two_records_resolves_through_the_first_that_lists_it()
        {
            var first = Record("one", "shared-host");
            var second = Record("two", "other-host\nshared-host");
            var r = ServerRecordResolver.Resolve(Manager(first, second), "shared-host");
            Assert.Same(first, r.Target!.Record);
        }

        [Fact]
        public void The_id_of_a_one_server_record_resolves_to_its_server()
        {
            var record = Record("solo", New);
            var r = ServerRecordResolver.Resolve(Manager(record), "solo");
            Assert.Equal(New, r.Target!.Server);
        }

        [Fact]
        public void The_id_of_a_multi_server_record_is_refused_with_a_sentence_never_the_first_server()
        {
            var r = ServerRecordResolver.Resolve(Manager(TwoServer()), "pair");
            Assert.Null(r.Target);
            Assert.Contains("holds 2 servers", r.Refusal, StringComparison.Ordinal);
            Assert.Contains(New, r.Refusal, StringComparison.Ordinal);
            Assert.Contains("Nothing was run", r.Refusal, StringComparison.Ordinal);
        }

        [Fact]
        public void The_id_of_a_record_with_no_server_is_refused()
        {
            var r = ServerRecordResolver.Resolve(Manager(Record("empty", "   ")), "empty");
            Assert.Null(r.Target);
            Assert.Contains("lists no server", r.Refusal, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("no-such-host")]
        public void Nothing_registered_resolves_to_neither_a_target_nor_a_refusal(string? asked)
        {
            var r = ServerRecordResolver.Resolve(Manager(TwoServer()), asked);
            Assert.Null(r.Target);
            Assert.Null(r.Refusal);
        }

        [Fact]
        public void A_refusal_reaches_the_callback_and_builds_no_connection_string()
        {
            string? seen = null;
            var cs = ServerRecordResolver.ConnectionString(Manager(TwoServer()), "pair", "master", s => seen = s);
            Assert.Null(cs);
            Assert.NotNull(seen);
        }

        // The executor, end to end to the connection string it would open (C3-H1), is in
        // Gated/ServerRecordResolverExecutorTests.cs: DbatoolsRemediationExecutor is not in the community build.
    }
}
