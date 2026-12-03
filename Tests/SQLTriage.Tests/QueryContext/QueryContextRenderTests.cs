/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Globalization;
using FluentAssertions;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Unit tests for <see cref="QueryContextRender"/> (lane drilldown-text-defects, INV-2..INV-4).
/// </summary>
public sealed class QueryContextRenderTests
{
    [Fact]
    public void MatchNote_omits_same_table_and_maps_each_other_match_kind()
    {
        QueryContextRender.MatchNote(MatchedBy.Table).Should().BeNull();
        QueryContextRender.MatchNote(MatchedBy.Handle).Should().Be(QueryContextText.MatchedByHandle);
        QueryContextRender.MatchNote(MatchedBy.Text).Should().Be(QueryContextText.MatchedByText);
        QueryContextRender.MatchNote(MatchedBy.QueryHash).Should().Be(QueryContextText.MatchedByHash);

        foreach (var kind in Enum.GetValues<MatchedBy>())
        {
            if (kind == MatchedBy.Table)
                QueryContextRender.MatchNote(kind).Should().BeNull();
            else
                QueryContextRender.MatchNote(kind).Should().NotBeNullOrWhiteSpace(kind.ToString());
        }
    }

    [Fact]
    public void LocalTime_formats_stored_iso_utc_literal_as_local_short_general()
    {
        var expected = new DateTime(2026, 10, 14, 15, 56, 36, 648, DateTimeKind.Utc)
            .ToLocalTime()
            .ToString("g", CultureInfo.CurrentCulture);

        QueryContextRender.LocalTime("2026-10-14T15:56:36.6480000Z").Should().Be(expected);
    }

    [Fact]
    public void LocalTime_parses_iso_utc_string_to_the_same_text_as_parsed_datetime()
    {
        const string iso = "2026-10-14T09:00:00Z";
        var parsed = DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        QueryContextRender.LocalTime(iso).Should().Be(QueryContextRender.LocalTime(parsed));
    }

    [Theory]
    [InlineData("not-a-timestamp")]
    [InlineData("")]
    [InlineData("   ")]
    public void LocalTime_returns_unparseable_string_unchanged(string raw)
    {
        QueryContextRender.LocalTime(raw).Should().Be(raw);
    }

    [Fact]
    public void LocalTime_treats_unspecified_datetime_kind_as_utc()
    {
        var unspecified = new DateTime(2026, 10, 14, 15, 56, 36, DateTimeKind.Unspecified);
        var utc = new DateTime(2026, 10, 14, 15, 56, 36, DateTimeKind.Utc);
        var local = utc.ToLocalTime();

        QueryContextRender.LocalTime(unspecified).Should().Be(QueryContextRender.LocalTime(utc));
        QueryContextRender.LocalTime(local).Should().Be(QueryContextRender.LocalTime(utc));
    }

    [Fact]
    public void LockingEmptyNote_returns_at_most_one_sentence_across_history_and_counts()
    {
        QueryContextRender.LockingEmptyNote(HistoryState.NothingStored, 0, 0, 0).Should().Be(QueryContextText.HistoryNotCaptured);
        QueryContextRender.LockingEmptyNote(HistoryState.NothingStored, 0, 0, 1).Should().Be(QueryContextText.HistoryNotCaptured);
        QueryContextRender.LockingEmptyNote(HistoryState.NothingStored, 1, 1, 0).Should().Be(QueryContextText.HistoryNotCaptured);

        QueryContextRender.LockingEmptyNote(HistoryState.Stored, 0, 0, 0).Should().Be(QueryContextText.HistoryNoneForQuery);
        QueryContextRender.LockingEmptyNote(HistoryState.Stored, 0, 0, 1).Should().Be(QueryContextText.HistoryNoneForQuery);

        QueryContextRender.LockingEmptyNote(HistoryState.Stored, 1, 0, 0).Should().BeNull();
        QueryContextRender.LockingEmptyNote(HistoryState.Stored, 0, 1, 0).Should().BeNull();
        QueryContextRender.LockingEmptyNote(HistoryState.Stored, 1, 1, 1).Should().BeNull();
    }
}
