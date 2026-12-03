/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-5 (lane one-instance-selector-scales-to-many, 2026-10-15): the pure logic behind ServerSelector.razor:
/// filter, keyboard, grouping, at 60 items.
/// </summary>
public sealed class ServerSelectorModelTests
{
    private static IReadOnlyList<ServerConnection> SixtyRecords()
    {
        var list = new List<ServerConnection>();
        for (var i = 1; i <= 60; i++)
        {
            list.Add(new ServerConnection
            {
                ServerNames = $"gl-scale-{i:00}.invalid",
                Environment = i <= 20 ? "Production" : i <= 40 ? "Dev" : null,
                Tags = i % 10 == 0 ? new List<string> { "finance" } : new List<string>(),
                IsEnabled = true,
                UseWindowsAuthentication = true,
            });
        }
        return list;
    }

    [Fact]
    public void Sixty_servers_group_by_environment_with_no_environment_last()
    {
        var model = new ServerSelectorModel(ServerSelectorModel.FromRecords(SixtyRecords()), allowAll: false);

        Assert.Equal(60, model.Visible.Count);
        var headers = model.Rows.Where(r => r.Header != null).Select(r => r.Header).ToList();
        Assert.Equal(new[] { "Dev", "Production", ServerSelectorModel.NoEnvironment }, headers);
        Assert.Equal("gl-scale-21.invalid", model.Visible[0].Key);       // Dev first (alphabetical)
        Assert.Equal("gl-scale-41.invalid", model.Visible[40].Key);      // ungrouped last
    }

    [Fact]
    public void The_filter_matches_label_environment_and_tag_ignoring_case()
    {
        var model = new ServerSelectorModel(ServerSelectorModel.FromRecords(SixtyRecords()), allowAll: false);

        model.SetFilter("SCALE-07");
        Assert.Equal(new[] { "gl-scale-07.invalid" }, model.Visible.Select(v => v.Key).ToArray());

        model.SetFilter("production");
        Assert.Equal(20, model.Visible.Count);

        model.SetFilter("FINANCE");
        Assert.Equal(6, model.Visible.Count);

        model.SetFilter("no-such-server");
        Assert.Empty(model.Visible);
        Assert.Equal(-1, model.ActiveIndex);
        Assert.Equal(ServerSelectorKeyAction.None, model.OnKey("Enter"));

        model.SetFilter("");
        Assert.Equal(60, model.Visible.Count);
    }

    [Fact]
    public void Arrows_wrap_home_end_jump_enter_picks_escape_closes()
    {
        var model = new ServerSelectorModel(ServerSelectorModel.FromRecords(SixtyRecords()), allowAll: false);
        Assert.Equal(0, model.ActiveIndex);

        Assert.Equal(ServerSelectorKeyAction.Moved, model.OnKey("ArrowUp"));
        Assert.Equal(59, model.ActiveIndex);
        Assert.Equal(ServerSelectorKeyAction.Moved, model.OnKey("ArrowDown"));
        Assert.Equal(0, model.ActiveIndex);
        model.OnKey("ArrowDown");
        Assert.Equal(1, model.ActiveIndex);
        model.OnKey("End");
        Assert.Equal(59, model.ActiveIndex);
        model.OnKey("Home");
        Assert.Equal(0, model.ActiveIndex);

        Assert.Equal(ServerSelectorKeyAction.Pick, model.OnKey("Enter"));
        Assert.Equal(model.Visible[0], model.Active);
        Assert.Equal(ServerSelectorKeyAction.Close, model.OnKey("Escape"));
        Assert.Equal(ServerSelectorKeyAction.None, model.OnKey("a"));
    }

    [Fact]
    public void The_highlight_follows_the_filter_and_highlight_finds_a_key()
    {
        var model = new ServerSelectorModel(ServerSelectorModel.FromRecords(SixtyRecords()), allowAll: false);
        model.Highlight("GL-SCALE-30.INVALID");
        Assert.Equal("gl-scale-30.invalid", model.Active?.Key);

        model.SetFilter("scale-5");
        Assert.InRange(model.ActiveIndex, 0, model.Visible.Count - 1); // clamped into the filtered rows
    }

    [Fact]
    public void All_servers_is_offered_only_when_the_host_allows_it_and_comes_first()
    {
        var items = ServerSelectorModel.FromNames(new[] { "A", "B" }, null);
        var without = new ServerSelectorModel(items, allowAll: false);
        Assert.DoesNotContain(without.Visible, v => v.IsAll);

        var with = new ServerSelectorModel(items, allowAll: true);
        Assert.True(with.Visible[0].IsAll);
        Assert.Equal(ServerSelectorModel.AllLabel, with.Visible[0].Label);
        with.Highlight(null);
        Assert.True(with.Active?.IsAll);
    }

    [Fact]
    public void Global_items_exclude_disabled_records_and_dedupe_ignoring_case_but_keep_aliases()
    {
        var records = new[]
        {
            new ServerConnection { ServerNames = @".\NEW2022", IsEnabled = true },
            new ServerConnection { ServerNames = @"MSI\NEW2022", IsEnabled = true },
            new ServerConnection { ServerNames = @"msi\new2022", IsEnabled = true },   // a duplicate registration
            new ServerConnection { ServerNames = "SQL-OFF", IsEnabled = false },
            new ServerConnection { ServerNames = ".", IsEnabled = true },
        };
        var keys = ServerSelectorModel.FromRecords(records).Select(i => i.Key).ToArray();
        Assert.Equal(new[] { @".\NEW2022", @"MSI\NEW2022", "." }, keys);
        Assert.Equal("(local)", ServerSelectorModel.FromRecords(records).Last().Label);
    }

    [Fact]
    public void Id_items_group_by_the_record_with_that_id()
    {
        var prod = new ServerConnection { ServerNames = "P1", Environment = "Prod", IsEnabled = true };
        var items = ServerSelectorModel.FromIdItems(new[] { (prod.Id, "P1"), ("other", ".") }, new[] { prod });
        Assert.Equal("Prod", items[0].Group);
        Assert.Equal(ServerSelectorModel.NoEnvironment, items[1].Group);
        Assert.Equal("(local)", items[1].Label);
    }
}
