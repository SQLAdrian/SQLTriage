/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The Scheduled Tasks editor's server picker state (lane sched-multi-target, 2026-09-25). Pure,
    /// so it runs on BOTH profiles; the page's save path through it is
    /// <c>Gated/ScheduledTasksTargetPickerWiringTests</c> (full build only). The invariant, at the
    /// declaration: opening a task and saving it never drops or widens its selection.
    /// </summary>
    public class ScheduledTaskTargetPickerTests
    {
        private const string ServerA = @"SRVA\INST";
        private const string ServerB = @"SRVB\INST";
        private const string Ghost = @"GHOST\NOT-CONFIGURED";

        private static ServerConnection Conn(string serverNames) =>
            new() { Id = Guid.NewGuid().ToString(), ServerNames = serverNames, IsEnabled = true };

        private static string Rows(ScheduledTaskTargetPicker p) =>
            string.Join(" | ", p.Rows.Select(r => $"{r.Server}{(r.Ticked ? " [x]" : " [ ]")}{(r.Unowned ? " FLAGGED" : "")}"));

        [Fact]
        public void Rows_are_one_per_distinct_server_across_enabled_connections_deduped_by_the_engines_alias_policy()
        {
            var machine = Environment.MachineName;
            var connections = new[]
            {
                Conn($".\\OLD2017\n{ServerA}"),
                Conn($"{machine}\\OLD2017"),          // alias of .\OLD2017
                Conn($"{ServerA.ToLowerInvariant()}\n{ServerB}"),   // case-only duplicate of ServerA
            };

            var picker = ScheduledTaskTargetPicker.For(TaskTargets.All(), connections);

            Assert.Equal(new[] { @".\OLD2017", ServerA, ServerB }, picker.Rows.Select(r => r.Server).ToArray());
            Assert.All(picker.Rows, r => Assert.False(r.Unowned));
        }

        [Fact]
        public void An_All_task_opens_as_All_with_nothing_ticked_and_saves_All()
        {
            var picker = ScheduledTaskTargetPicker.For(TaskTargets.All(), new[] { Conn(ServerA), Conn(ServerB) });

            Assert.True(picker.AllEnabled);
            Assert.Equal(0, picker.TickedCount);
            Assert.Null(picker.Refusal);
            Assert.Equal(TaskTargets.All(), picker.ToTargets());
        }

        [Fact]
        public void A_chosen_task_ticks_its_rows_and_saves_the_same_set_in_the_same_order()
        {
            var picker = ScheduledTaskTargetPicker.For(
                TaskTargets.Chosen(new[] { ServerB, ServerA }), new[] { Conn(ServerA), Conn(ServerB) });

            Assert.False(picker.AllEnabled);
            Assert.Equal(2, picker.TickedCount);
            Assert.Equal(TaskTargets.Chosen(new[] { ServerB, ServerA }), picker.ToTargets());
        }

        [Fact]
        public void Switching_to_All_saves_All_and_switching_to_Chosen_saves_the_ticked_rows()
        {
            var picker = ScheduledTaskTargetPicker.For(TaskTargets.One(ServerA), new[] { Conn(ServerA), Conn(ServerB) });

            picker.AllEnabled = true;
            Assert.Equal(TaskTargets.All(), picker.ToTargets());

            picker.AllEnabled = false;
            picker.Rows.Single(r => r.Server == ServerB).Ticked = true;
            Assert.Equal(TaskTargets.Chosen(new[] { ServerA, ServerB }), picker.ToTargets());

            picker.SetAll(false);
            picker.Rows.Single(r => r.Server == ServerB).Ticked = true;
            Assert.Equal(TaskTargets.One(ServerB), picker.ToTargets());
        }

        [Fact]
        public void An_unowned_chosen_member_is_kept_as_a_flagged_TICKED_row_so_opening_and_saving_never_drops_it()
        {
            var picker = ScheduledTaskTargetPicker.For(
                TaskTargets.Chosen(new[] { ServerA, Ghost }), new[] { Conn(ServerA), Conn(ServerB) });

            var ghost = Assert.Single(picker.Rows, r => r.Unowned);
            Assert.Equal(Ghost, ghost.Server);
            Assert.True(ghost.Ticked, Rows(picker));
            Assert.Equal(TaskTargets.Chosen(new[] { ServerA, Ghost }), picker.ToTargets());

            // Only an operator's untick removes it.
            ghost.Ticked = false;
            Assert.Equal(TaskTargets.One(ServerA), picker.ToTargets());
        }

        [Fact]
        public void A_chosen_alias_ticks_the_declared_row_and_is_not_flagged_and_keeps_its_saved_spelling()
        {
            var machine = Environment.MachineName;
            var picker = ScheduledTaskTargetPicker.For(
                TaskTargets.One(@".\OLD2017"), new[] { Conn($"{machine}\\OLD2017"), Conn(ServerB) });

            var ticked = Assert.Single(picker.Rows, r => r.Ticked);
            Assert.Equal($"{machine}\\OLD2017", ticked.Server);
            Assert.DoesNotContain(picker.Rows, r => r.Unowned);
            Assert.Equal(2, picker.Rows.Count);
            Assert.Equal(TaskTargets.One(@".\OLD2017"), picker.ToTargets());
        }

        [Fact]
        public void Chosen_with_nothing_ticked_is_refused_with_a_reason_and_ToTargets_will_not_produce_a_set()
        {
            var picker = ScheduledTaskTargetPicker.For(TaskTargets.All(), new[] { Conn(ServerA), Conn(ServerB) });
            picker.AllEnabled = false;

            Assert.Equal(0, picker.TickedCount);
            Assert.Equal(ScheduledTaskTargetPicker.NothingTickedRefusal, picker.Refusal);
            Assert.Equal("Choose at least one server, or pick All enabled servers. The task was not saved.", picker.Refusal);
            Assert.Throws<InvalidOperationException>(() => picker.ToTargets());
        }

        [Fact]
        public void An_empty_chosen_set_opens_as_Chosen_with_nothing_ticked_and_is_refused_until_a_server_is_ticked()
        {
            var picker = ScheduledTaskTargetPicker.For(TaskTargets.Chosen(Array.Empty<string>()), new[] { Conn(ServerA) });

            Assert.False(picker.AllEnabled);
            Assert.NotNull(picker.Refusal);
            picker.SetAll(true);
            Assert.True(picker.AllTicked);
            Assert.Equal(TaskTargets.One(ServerA), picker.ToTargets());
        }

        [Fact]
        public void With_no_enabled_connections_a_chosen_task_still_shows_every_member_flagged_and_ticked()
        {
            var picker = ScheduledTaskTargetPicker.For(TaskTargets.Chosen(new[] { ServerA, ServerB }), Array.Empty<ServerConnection>());

            Assert.Equal(new[] { ServerA, ServerB }, picker.Rows.Select(r => r.Server).ToArray());
            Assert.All(picker.Rows, r => { Assert.True(r.Unowned); Assert.True(r.Ticked); });
            Assert.Equal(TaskTargets.Chosen(new[] { ServerA, ServerB }), picker.ToTargets());
        }
    }
}
