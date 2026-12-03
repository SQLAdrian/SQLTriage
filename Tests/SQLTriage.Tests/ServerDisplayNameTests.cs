/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-4 (lane one-instance-selector-scales-to-many, 2026-10-15): ONE name per server, from
/// <see cref="ServerDisplayName.For"/>. The registered spelling wins, "." is "(local)", aliases are never merged,
/// and what the server reports about itself is only ever secondary text.
/// </summary>
public sealed class ServerDisplayNameTests
{
    private static ServerConnection Record(string serverNames, string? environment = null) =>
        new() { ServerNames = serverNames, Environment = environment, IsEnabled = true, UseWindowsAuthentication = true };

    [Fact]
    public void The_bare_default_instance_is_shown_as_local()
    {
        Assert.Equal("(local)", ServerDisplayName.For(Record("."), "."));
        Assert.Equal("(local)", ServerDisplayName.Label("."));
        Assert.Equal("(local)", ServerDisplayName.For(Record("."), null));
    }

    [Fact]
    public void A_named_instance_on_dot_keeps_its_own_spelling()
    {
        Assert.Equal(@".\NEW2022", ServerDisplayName.For(Record(@".\NEW2022"), @".\NEW2022"));
    }

    [Fact]
    public void The_record_spelling_wins_over_the_callers_case()
    {
        Assert.Equal(@"MSI\NEW2022", ServerDisplayName.For(Record(@"MSI\NEW2022"), @"msi\new2022"));
    }

    [Fact]
    public void Every_list_separator_and_a_port_survive_the_one_function()
    {
        // The toolbar's old Split('\n', ',')[0] missed ';' and cut "SQL01,56510" at the port.
        var record = Record("SQL01,56510;SQL02\nSQL03");
        Assert.Equal("SQL01,56510", ServerDisplayName.For(record, null));
        Assert.Equal("SQL02", ServerDisplayName.For(record, "sql02"));
        Assert.Equal("SQL03", ServerDisplayName.For(record, "SQL03"));
    }

    [Fact]
    public void Aliases_are_never_merged()
    {
        var dot = ServerDisplayName.For(Record(@".\NEW2022"), @".\NEW2022");
        var msi = ServerDisplayName.For(Record(@"MSI\NEW2022"), @"MSI\NEW2022");
        Assert.NotEqual(dot, msi);
    }

    [Fact]
    public void The_selection_label_names_the_owner_of_the_selected_instance()
    {
        var a = Record(@".\NEW2022");
        var b = Record(@"MSI\OLD2017");
        var records = new[] { a, b };
        Assert.Equal(@"MSI\OLD2017", ServerDisplayName.ForSelection(records, b, @"msi\old2017"));
        // A selected name no record lists falls back to the current record's first server, never the raw name.
        Assert.Equal(@".\NEW2022", ServerDisplayName.ForSelection(records, a, @"MSI\NEW2022"));
        Assert.Equal(ServerDisplayName.None, ServerDisplayName.ForSelection(records, null, null));
    }

    [Fact]
    public void What_the_server_reports_is_secondary_text_only()
    {
        Assert.Equal(@"reports as MSI\NEW2022", ServerDisplayName.ReportsAs(@".\NEW2022", @"MSI\NEW2022"));
        Assert.Null(ServerDisplayName.ReportsAs(@"MSI\NEW2022", @"msi\new2022"));
        Assert.Null(ServerDisplayName.ReportsAs(@"MSI\NEW2022", null));
    }
}
