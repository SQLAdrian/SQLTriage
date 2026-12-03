/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Capacity;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// K7b, W7-05 (lane antigravity-waves-1-7-land, A2 wave 1 tail). INVARIANT: a consolidation settings read that FAILED is
/// never shown as "Stopped". The collector's state is then Unknown with the sentence "could not read the consolidation
/// settings", it reads the settings again (<c>RetryConfigRead</c>, which every tick calls), and an operator's Start or
/// Stop ends the unknown.
///
/// <para>RED on the base (7618e0b8): the constructor read <c>GetConfig(KeyGlobal).Value == "1"</c> without the
/// could-not-read flag, so a store that could not be read gave IsEnabled false and the page said "Stopped". The new
/// members are read by name (reflection) so this file compiles on the base and fails there by assertion.</para>
///
/// <para>NOT COVERED here: the call of RetryConfigRead inside the timer tick. The tick first asks AlertEngineGate, whose
/// answer in a test process depends on the host lease of the box, so the retry is driven directly.</para>
/// </summary>
public sealed class ConsolidationCollectorConfigUnreadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ccu-" + Guid.NewGuid().ToString("N"));

    public ConsolidationCollectorConfigUnreadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class LockedModel : IConsolidationModelProvider
    {
        public ConsolidationModel? Current => null;
        public bool IsUnlocked => false;
        public bool IsLicensed => false;
    }

    private string NewStorePath() => Path.Combine(_dir, $"ch-{Guid.NewGuid():N}.db");

    private ConsolidationCollector Collector(ConsolidationHistoryStore store)
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"sc-{Guid.NewGuid():N}.json"));
        return new ConsolidationCollector(NullLogger<ConsolidationCollector>.Instance,
            new ConsolidationAnalysisService(manager, NullLogger<ConsolidationAnalysisService>.Instance), store, new LockedModel());
    }

    /// <summary>Runs SQL on the store file with the product key, outside the store object (the house pattern:
    /// HistoryReadOtherStoresCouldNotReadTests.DropTableAfterInit).</summary>
    private static void Sql(string path, string sql)
    {
        SqliteConnection.ClearAllPools();
        using (var conn = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWrite;Cache=Shared"))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private static object? Member(ConsolidationCollector collector, string name)
    {
        var property = typeof(ConsolidationCollector).GetProperty(name);
        Assert.True(property != null,
            $"ConsolidationCollector.{name} does not exist: a failed settings read cannot be told from Stopped (W7-05).");
        return property!.GetValue(collector);
    }

    private static string State(ConsolidationCollector collector) => Member(collector, "State")!.ToString()!;

    private static string Retry(ConsolidationCollector collector)
    {
        var method = typeof(ConsolidationCollector).GetMethod("RetryConfigRead", Type.EmptyTypes);
        Assert.True(method != null, "ConsolidationCollector.RetryConfigRead() does not exist: an unread switch is never read again (W7-05).");
        return method!.Invoke(collector, null)!.ToString()!;
    }

    /// <summary>A store that was switched ON, then cannot be read at start: Unknown with the sentence, never Stopped.</summary>
    private (ConsolidationCollector Collector, string Path) UnreadAtStart()
    {
        var path = NewStorePath();
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, path);
        store.SetConfig("global_enabled", "1");
        Sql(path, "DROP TABLE consolidation_collector_config;");
        Assert.True(store.GetConfig("global_enabled").CouldNotRead, "fixture: the settings read must fail");
        return (Collector(store), path);
    }

    [Fact]
    public void A_settings_read_that_fails_at_start_is_Unknown_with_the_sentence_and_not_Stopped()
    {
        var (collector, _) = UnreadAtStart();
        using (collector)
        {
            Assert.Equal("Unknown", State(collector));
            Assert.True((bool)Member(collector, "ConfigCouldNotRead")!);
            var note = Member(collector, "StateNote") as string;
            Assert.NotNull(note);
            Assert.Contains("could not read the consolidation settings", note);
            Assert.False(collector.IsEnabled, "an unknown switch must not start sampling");
        }
    }

    [Fact]
    public void The_next_read_heals_an_unknown_state_from_what_the_store_holds()
    {
        var (collector, path) = UnreadAtStart();
        using (collector)
        {
            Assert.Equal("Unknown", Retry(collector));   // still unreadable: still Unknown

            Sql(path, "CREATE TABLE consolidation_collector_config (k TEXT PRIMARY KEY, v TEXT NOT NULL); "
                + "INSERT INTO consolidation_collector_config (k, v) VALUES ('global_enabled', '1'), ('cadence_minutes', '30');");

            Assert.Equal("Running", Retry(collector));
            Assert.True(collector.IsEnabled);
            Assert.Equal(30, collector.CadenceMinutes);
            Assert.Null(Member(collector, "StateNote"));
        }
    }

    [Fact]
    public void A_readable_store_with_nothing_saved_is_Stopped_and_carries_no_note()
    {
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, NewStorePath());
        using var collector = Collector(store);
        Assert.Equal("Stopped", State(collector));
        Assert.False((bool)Member(collector, "ConfigCouldNotRead")!);
        Assert.Null(Member(collector, "StateNote"));
    }

    [Fact]
    public void An_operator_stop_ends_the_unknown()
    {
        var (collector, _) = UnreadAtStart();
        using (collector)
        {
            Assert.Equal("Unknown", State(collector));
            collector.Stop("tester");
            Assert.Equal("Stopped", State(collector));
            Assert.Null(Member(collector, "StateNote"));
        }
    }

    /// <summary>
    /// A3 gate MUT-07 (T3-R3 add). Shape row: Stop(actor) while ServerFlagsCouldNotRead -> the flag is cleared, because
    /// a stopped collector reads no switches. RED on the base 3f2f263d: Stop cleared ConfigCouldNotRead only, so a
    /// stopped collector went on saying "could not read which servers are switched on" until Retry or Start.
    /// The tick cannot be driven here (see the class comment), so the flag is set as a failed tick sets it, through
    /// its own private setter; the store itself is readable.
    /// </summary>
    [Fact]
    public void An_operator_stop_clears_the_note_of_unread_server_switches()
    {
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, NewStorePath());
        using var collector = Collector(store);

        var flag = typeof(ConsolidationCollector).GetProperty("ServerFlagsCouldNotRead");
        var setter = flag?.GetSetMethod(nonPublic: true);
        Assert.True(setter != null, "fixture: ConsolidationCollector.ServerFlagsCouldNotRead has no setter to stand in for a failed tick");
        setter!.Invoke(collector, new object[] { true });
        Assert.Contains("could not read which servers are switched on", Member(collector, "StateNote") as string);

        collector.Stop("tester");

        Assert.False((bool)flag!.GetValue(collector)!,
            "Stop must clear ServerFlagsCouldNotRead: a stopped collector reads no switches (MUT-07)");
        Assert.Equal("Stopped", State(collector));
        Assert.Null(Member(collector, "StateNote"));
    }
}
