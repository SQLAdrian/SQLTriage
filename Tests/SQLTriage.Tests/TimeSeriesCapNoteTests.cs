/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// W1R3 (lane antigravity-waves-1-7-land, A2 wave 1 tail). INVARIANT: the chart point cap of
/// <c>liveQueriesCacheStore.GetTimeSeriesAsync</c> is never silent. A window that holds more rows than the cap comes back
/// as the NEWEST cap rows, oldest first, and the returned list carries "showing the newest N points" in a field a caller
/// can show (<c>CappedTimeSeries.CapNote</c>, read here by name so this file compiles on the base).
///
/// <para>RED on the base (7618e0b8): the read was <c>ORDER BY time_value LIMIT cap</c>, which kept the OLDEST rows and
/// returned a plain list with no note.</para>
///
/// <para>The cap is the shipped default (2000: no settings service), as in MetricRetentionTests: the default is what a
/// client runs, and the settings clamp (500 to 10000) leaves no small cap to test with.</para>
/// </summary>
public sealed class TimeSeriesCapNoteTests : IDisposable
{
    private const int ShippedPointCap = 2000;
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tscap-" + Guid.NewGuid().ToString("N"));

    public TimeSeriesCapNoteTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private liveQueriesCacheStore Store() => new(null, null, Path.Combine(_dir, $"cache-{Guid.NewGuid():N}.db"));

    private static List<TimeSeriesPoint> Points(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new TimeSeriesPoint { Time = Start.AddMinutes(i), Series = "s", Value = i })
            .ToList();

    /// <summary>Writes go through the batch pump, which completes the write's task before the batch commits
    /// (MetricRetentionTests.WaitForTimeSeriesRows): read until the rows are there. One upsert is one transaction, so a
    /// read sees none of it or all of it.</summary>
    private static async Task<List<TimeSeriesPoint>> SeedAndRead(liveQueriesCacheStore store, int count, int expected)
    {
        await store.UpsertTimeSeriesAsync("q", "SRV", Points(count), DateTime.UtcNow);
        var from = Start.AddHours(-1);
        var to = Start.AddDays(7);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var read = await store.GetTimeSeriesAsync("q", "SRV", from, to);
            if (read.Count >= expected) return read;
            await Task.Delay(25);
        }
        var last = await store.GetTimeSeriesAsync("q", "SRV", from, to);
        last.Should().HaveCountGreaterThanOrEqualTo(expected, "the seed never reached disk");
        return last;
    }

    private static string? CapNote(List<TimeSeriesPoint> read) =>
        read.GetType().GetProperty("CapNote")?.GetValue(read) as string;

    [Fact]
    public async Task A_window_past_the_cap_returns_the_newest_points_oldest_first_and_says_so()
    {
        using var store = Store();
        var read = await SeedAndRead(store, ShippedPointCap + 1, ShippedPointCap);

        read.Should().HaveCount(ShippedPointCap);
        read[^1].Value.Should().Be(ShippedPointCap, "the newest reading is kept");
        read[0].Value.Should().Be(1, "the one reading past the cap that is left out is the OLDEST");
        read.Select(p => p.Value).Should().BeInAscendingOrder("callers get the series oldest first, as before");
        CapNote(read).Should().Be(
            string.Format(CultureInfo.CurrentCulture, "showing the newest {0:N0} points", ShippedPointCap),
            "a cut window must say it was cut");
        StoreHelperNote(read).Should().Be(CapNote(read), "the store's helper reads the same note off the list");
    }

    [Fact]
    public async Task A_window_of_exactly_the_cap_is_whole_and_carries_no_note()
    {
        using var store = Store();
        var read = await SeedAndRead(store, ShippedPointCap, ShippedPointCap);

        read.Should().HaveCount(ShippedPointCap);
        read[0].Value.Should().Be(0);
        read[^1].Value.Should().Be(ShippedPointCap - 1);
        CapNote(read).Should().BeNull("nothing was left out");
    }

    [Fact]
    public async Task A_window_under_the_cap_carries_no_note()
    {
        using var store = Store();
        var read = await SeedAndRead(store, 5, 5);

        read.Select(p => p.Value).Should().Equal(0, 1, 2, 3, 4);
        CapNote(read).Should().BeNull();
    }

    /// <summary><c>liveQueriesCacheStore.TimeSeriesCapNote(list)</c>, by name (absent on the base: null).</summary>
    private static string? StoreHelperNote(List<TimeSeriesPoint> read) =>
        typeof(liveQueriesCacheStore).GetMethod("TimeSeriesCapNote")?.Invoke(null, new object?[] { read }) as string;
}
