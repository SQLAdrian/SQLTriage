/* In the name of God, the Merciful, the Compassionate */
/*
 * ServersPagerClampTests - sweep 2, lane sweep2-wp2a (2026-09-22). The Pages/Servers.razor twin of
 * G-C10. INVARIANT: the page shown is always within 1..total pages after ANY change to the list.
 *
 * The Environment and Tag filter chips narrow the server list without touching _currentPage, so
 * filtering from page 2 used to leave the page on 2 over a list with one page: an empty grid under
 * "Page 2 of 1", with Next enabled because 2 != 1. The fix clamps where the page is READ
 * (CurrentPage, and _pagedConnections writes the clamped value back).
 *
 * WHAT THIS DRIVES, AND WHAT IT DOES NOT. The page's own members, by reflection, on a real instance
 * of SQLTriage.Pages.Servers with its connection list and filter fields set directly. That proves the
 * clamp and the rows it selects. It does NOT render the page or click its chips: Servers injects a
 * large service graph, and the pager markup (which reads CurrentPage) is not rendered here. The
 * rendered and clicked proof of the same pattern is Gated/AlertsPagerAndRoutedQueryRenderTests on
 * Pages/Alerts.razor. Servers ships in community too, so this class runs on both profiles.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests
{
    public class ServersPagerClampTests
    {
        [Fact]
        public void Filtering_or_shrinking_from_a_later_page_shows_a_page_that_exists()
        {
            var page = new SQLTriage.Pages.Servers();
            var list = (List<ServerConnection>)Get(page, "Connections")!;
            for (int i = 1; i <= 20; i++)
                list.Add(new ServerConnection { ServerNames = $"wp2a-{i:00}", Environment = i <= 3 ? "Prod" : "Dev" });

            var broken = new List<string>();
            Set(page, "_currentPage", 2);
            Check(page, broken, "20 servers, page 2", current: 2, total: 2, names: Names(16, 20));

            // The chip handler only sets the filter field; it never touches the page.
            Set(page, "_filterEnvironment", "Prod");
            Check(page, broken, "filtered to Prod from page 2", current: 1, total: 1, names: Names(1, 3));
            if ((int)Get(page, "_currentPage")! != 1)
                broken.Add($"After filtering to Prod the stored page is {Get(page, "_currentPage")}, not 1. CHECK that _pagedConnections writes the clamped page back in Pages/Servers.razor.");

            // Clearing the chip must not jump back to the stale page 2.
            Set(page, "_filterEnvironment", null);
            Check(page, broken, "filter cleared", current: 1, total: 2, names: Names(1, 15));

            // A delete that shrinks the list under page 2 lands on the last real page.
            Set(page, "_currentPage", 2);
            list.RemoveRange(14, 6);
            Check(page, broken, "14 servers left while on page 2", current: 1, total: 1, names: Names(1, 14));

            Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
        }

        private static void Check(object page, List<string> broken, string when, int current, int total, string[] names)
        {
            var shownPage = (int)Get(page, "CurrentPage")!;
            var totalPages = (int)Get(page, "_totalPages")!;
            var rows = ((IEnumerable<ServerConnection>)Get(page, "_pagedConnections")!).Select(c => c.ServerNames).ToArray();
            if (shownPage != current || totalPages != total)
                broken.Add($"{when}: the pager would read 'Page {shownPage} of {totalPages}', expected 'Page {current} of {total}'. CHECK CurrentPage and _totalPages in Pages/Servers.razor.");
            if (!rows.SequenceEqual(names))
                broken.Add($"{when}: the grid would show [{string.Join(",", rows)}], expected [{string.Join(",", names)}]. CHECK _pagedConnections in Pages/Servers.razor.");
        }

        private static string[] Names(int first, int last) =>
            Enumerable.Range(first, last - first + 1).Select(i => $"wp2a-{i:00}").ToArray();

        private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

        private static object? Get(object target, string name)
        {
            var t = target.GetType();
            var f = t.GetField(name, Any);
            if (f != null) return f.GetValue(target);
            var p = t.GetProperty(name, Any) ?? throw new MissingMemberException(t.FullName, name);
            return p.GetValue(target);
        }

        private static void Set(object target, string name, object? value) =>
            (target.GetType().GetField(name, Any) ?? throw new MissingFieldException(target.GetType().FullName, name))
                .SetValue(target, value);
    }
}
