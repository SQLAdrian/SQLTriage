/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Components.Shared
{
    /// <summary>One pickable server in <see cref="ServerSelectorModel"/>.</summary>
    /// <param name="Key">What the host receives: the server name (name mode, Global mode) or the item Id (Id mode).</param>
    /// <param name="Label">The canonical display name (<see cref="ServerDisplayName"/>).</param>
    /// <param name="Group">The owning record's Environment, or <see cref="ServerSelectorModel.NoEnvironment"/>.</param>
    /// <param name="Tags">The owning record's tags; searchable, never shown as a second name.</param>
    public sealed record ServerSelectorItem(string Key, string Label, string Group, IReadOnlyList<string> Tags)
    {
        /// <summary>True for the "All servers" entry a host opts into with AllowAllScope.</summary>
        public bool IsAll => ReferenceEquals(Key, ServerSelectorModel.AllKey);
    }

    /// <summary>A rendered row: a group header or an item. <see cref="Index"/> is the item's position among selectable rows.</summary>
    public sealed record ServerSelectorRow(string? Header, ServerSelectorItem? Item, int Index);

    /// <summary>What a key press asks the component to do.</summary>
    public enum ServerSelectorKeyAction { None, Moved, Pick, Close }

    /// <summary>
    /// The PURE logic of <c>ServerSelector.razor</c> (INV-5, lane one-instance-selector-scales-to-many,
    /// 2026-10-15): type-to-filter over label, key, group and tags; grouping by Environment with
    /// "(no environment)" last; arrow, Home/End, Enter and Escape. No Blazor types, so
    /// <c>ServerSelectorModelTests</c> drives it directly with 60 items.
    /// </summary>
    public sealed class ServerSelectorModel
    {
        /// <summary>Group of a server whose record names no Environment. Sorted last.</summary>
        public const string NoEnvironment = "(no environment)";

        /// <summary>The key of the "All servers" entry (compared by reference, so no server name can collide).</summary>
        public static readonly string AllKey = new string("\u0001all-servers".ToCharArray());

        public const string AllLabel = "All servers";

        private readonly IReadOnlyList<ServerSelectorItem> _items;
        private readonly bool _allowAll;

        public ServerSelectorModel(IReadOnlyList<ServerSelectorItem> items, bool allowAll)
        {
            _items = Order(items ?? Array.Empty<ServerSelectorItem>());
            _allowAll = allowAll;
            Recompute();
        }

        /// <summary>The filter text as typed.</summary>
        public string Filter { get; private set; } = "";

        /// <summary>Every item, in display order (grouped), before filtering. Excludes "All servers".</summary>
        public IReadOnlyList<ServerSelectorItem> Items => _items;

        /// <summary>The selectable rows after filtering, in display order ("All servers" first when allowed).</summary>
        public IReadOnlyList<ServerSelectorItem> Visible { get; private set; } = Array.Empty<ServerSelectorItem>();

        /// <summary>Headers and items to render, after filtering.</summary>
        public IReadOnlyList<ServerSelectorRow> Rows { get; private set; } = Array.Empty<ServerSelectorRow>();

        /// <summary>The keyboard-highlighted row among <see cref="Visible"/>; -1 when nothing is visible.</summary>
        public int ActiveIndex { get; private set; } = -1;

        public ServerSelectorItem? Active => ActiveIndex >= 0 && ActiveIndex < Visible.Count ? Visible[ActiveIndex] : null;

        public void SetFilter(string? text)
        {
            Filter = text ?? "";
            Recompute();
        }

        /// <summary>Highlights the row whose key is <paramref name="key"/> (null = "All servers"), when visible.</summary>
        public void Highlight(string? key)
        {
            for (var i = 0; i < Visible.Count; i++)
            {
                var item = Visible[i];
                if (key == null ? item.IsAll : (!item.IsAll && string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)))
                {
                    ActiveIndex = i;
                    return;
                }
            }
        }

        /// <summary>
        /// One key press. ArrowDown/ArrowUp move (wrapping), Home/End jump, Enter picks the highlighted
        /// row, Escape closes. Any other key is <see cref="ServerSelectorKeyAction.None"/>.
        /// </summary>
        public ServerSelectorKeyAction OnKey(string? key)
        {
            switch (key)
            {
                case "ArrowDown":
                    if (Visible.Count == 0) return ServerSelectorKeyAction.None;
                    ActiveIndex = ActiveIndex < 0 ? 0 : (ActiveIndex + 1) % Visible.Count;
                    return ServerSelectorKeyAction.Moved;
                case "ArrowUp":
                    if (Visible.Count == 0) return ServerSelectorKeyAction.None;
                    ActiveIndex = ActiveIndex <= 0 ? Visible.Count - 1 : ActiveIndex - 1;
                    return ServerSelectorKeyAction.Moved;
                case "Home":
                    if (Visible.Count == 0) return ServerSelectorKeyAction.None;
                    ActiveIndex = 0;
                    return ServerSelectorKeyAction.Moved;
                case "End":
                    if (Visible.Count == 0) return ServerSelectorKeyAction.None;
                    ActiveIndex = Visible.Count - 1;
                    return ServerSelectorKeyAction.Moved;
                case "Enter":
                    return Active == null ? ServerSelectorKeyAction.None : ServerSelectorKeyAction.Pick;
                case "Escape":
                    return ServerSelectorKeyAction.Close;
                default:
                    return ServerSelectorKeyAction.None;
            }
        }

        /// <summary>True when <paramref name="item"/> matches <paramref name="filter"/> (case-insensitive substring of label, key, group or a tag).</summary>
        public static bool Matches(ServerSelectorItem item, string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return true;
            var f = filter.Trim();
            if (item.Label.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
            if (!item.IsAll && item.Key.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
            if (item.Group.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
            return item.Tags.Any(t => t != null && t.Contains(f, StringComparison.OrdinalIgnoreCase));
        }

        private void Recompute()
        {
            var visible = new List<ServerSelectorItem>();
            var rows = new List<ServerSelectorRow>();

            if (_allowAll)
            {
                var all = new ServerSelectorItem(AllKey, AllLabel, "", Array.Empty<string>());
                if (Matches(all, Filter))
                {
                    rows.Add(new ServerSelectorRow(null, all, visible.Count));
                    visible.Add(all);
                }
            }

            var matched = _items.Where(i => Matches(i, Filter)).ToList();
            // A header is noise when every server is ungrouped; show headers only when a group exists.
            var showHeaders = _items.Any(i => i.Group != NoEnvironment);
            string? lastGroup = null;
            foreach (var item in matched)
            {
                if (showHeaders && item.Group != lastGroup)
                {
                    rows.Add(new ServerSelectorRow(item.Group, null, -1));
                    lastGroup = item.Group;
                }
                rows.Add(new ServerSelectorRow(null, item, visible.Count));
                visible.Add(item);
            }

            Visible = visible;
            Rows = rows;
            ActiveIndex = visible.Count == 0 ? -1 : Math.Min(Math.Max(ActiveIndex, 0), visible.Count - 1);
        }

        /// <summary>Groups ordered by name (ignoring case) with "(no environment)" last; input order kept inside a group.</summary>
        private static IReadOnlyList<ServerSelectorItem> Order(IReadOnlyList<ServerSelectorItem> items) =>
            items
                .Select((item, i) => (item, i))
                .OrderBy(x => x.item.Group == NoEnvironment ? 1 : 0)
                .ThenBy(x => x.item.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.i)
                .Select(x => x.item)
                .ToList();

        // ── Item builders (one per host mode) ─────────────────────────────────────────────────

        private static string GroupOf(ServerConnection? record) =>
            string.IsNullOrWhiteSpace(record?.Environment) ? NoEnvironment : record!.Environment!.Trim();

        private static IReadOnlyList<string> TagsOf(ServerConnection? record) =>
            record?.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();

        /// <summary>
        /// Global mode: every server of every ENABLED record, keyed by the record's own spelling, deduped
        /// ignoring case (the first record that lists a name owns it, the <see cref="SelectedServerResolver.OwnerOf"/>
        /// rule). Aliases (<c>.\X</c>, <c>MSI\X</c>) are different names and stay separate.
        /// </summary>
        public static IReadOnlyList<ServerSelectorItem> FromRecords(IEnumerable<ServerConnection>? records)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<ServerSelectorItem>();
            foreach (var record in records ?? Array.Empty<ServerConnection>())
            {
                if (record == null || !record.IsEnabled) continue;
                foreach (var server in record.GetServerList())
                {
                    if (!seen.Add(server)) continue;
                    items.Add(new ServerSelectorItem(server, ServerDisplayName.For(record, server), GroupOf(record), TagsOf(record)));
                }
            }
            return items;
        }

        /// <summary>Name mode: the host's names, grouped by the enabled record that owns each one.</summary>
        public static IReadOnlyList<ServerSelectorItem> FromNames(IEnumerable<string>? names, IEnumerable<ServerConnection>? records)
        {
            var list = records?.ToList();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<ServerSelectorItem>();
            foreach (var name in names ?? Array.Empty<string>())
            {
                if (name == null || !seen.Add(name)) continue;
                var owner = SelectedServerResolver.OwnerOf(list, name);
                items.Add(new ServerSelectorItem(name, owner == null ? ServerDisplayName.Label(name) : ServerDisplayName.For(owner, name),
                    GroupOf(owner), TagsOf(owner)));
            }
            return items;
        }

        /// <summary>Id mode: the host's (Id, Label) pairs, grouped by the record with that Id, else by the owner of the label.</summary>
        public static IReadOnlyList<ServerSelectorItem> FromIdItems(IEnumerable<(string Id, string Label)>? pairs, IEnumerable<ServerConnection>? records)
        {
            var list = records?.ToList() ?? new List<ServerConnection>();
            var items = new List<ServerSelectorItem>();
            foreach (var (id, label) in pairs ?? Array.Empty<(string, string)>())
            {
                var record = list.FirstOrDefault(r => r != null && string.Equals(r.Id, id, StringComparison.Ordinal))
                             ?? SelectedServerResolver.OwnerOf(list, label);
                items.Add(new ServerSelectorItem(id ?? "", record == null ? ServerDisplayName.Label(label) : ServerDisplayName.For(record, label),
                    GroupOf(record), TagsOf(record)));
            }
            return items;
        }
    }
}
