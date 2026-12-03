/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The state behind the Scheduled Tasks editor's server picker (lane sched-multi-target,
    /// 2026-09-25, SCHED-D4 = A, SCHED-D5 = A): "All enabled servers" or "Chosen servers" with a
    /// checkbox grid. Pure (no page, no DI), so it compiles and is tested in BOTH profiles
    /// (ScheduledTaskTargetPickerTests); the page holds one and saves through <see cref="ToTargets"/>
    /// (ScheduledTasksTargetPickerWiringTests, full build only).
    ///
    /// <para><b>INVARIANT: opening a task and saving it never drops or widens its selection.</b>
    /// The rows are one per distinct server across the enabled connections, deduplicated with
    /// <see cref="ScheduledTaskEngine.IsSameServer"/>, the engine's own alias policy (never the
    /// exact-match <c>MultiInstanceTargetResolver</c>). Every chosen member is matched to a row with
    /// that same predicate, never by string, and ticks it. A member that matches NO declared server
    /// of any enabled connection is kept as a flagged extra row, TICKED, so saving keeps it (the
    /// engine then refuses it loudly) until an operator unticks it.</para>
    /// </summary>
    public sealed class ScheduledTaskTargetPicker
    {
        /// <summary>The refusal shown when "Chosen servers" is saved with nothing ticked. Nothing is written.</summary>
        public const string NothingTickedRefusal =
            "Choose at least one server, or pick All enabled servers. The task was not saved.";

        /// <summary>The flag beside a chosen server no enabled saved connection lists.</summary>
        public const string UnownedFlag = "not in any enabled saved connection: this server is skipped";

        /// <summary>One checkbox in the grid.</summary>
        public sealed class Row
        {
            internal Row(string server, bool unowned, string? member)
            {
                Server = server;
                Unowned = unowned;
                Member = member;
                Ticked = member != null;
            }

            /// <summary>The server as the owning connection declares it; for an unowned row, as chosen.</summary>
            public string Server { get; }

            /// <summary>True for a chosen server no enabled connection lists (shown flagged).</summary>
            public bool Unowned { get; }

            /// <summary>The chosen member this row was opened with, as it was saved; null for a row
            /// the task did not choose. Saving keeps this spelling, so an alias is never rewritten.</summary>
            public string? Member { get; }

            public bool Ticked { get; set; }
        }

        private readonly List<Row> _rows;
        private readonly List<string> _openedOrder;

        private ScheduledTaskTargetPicker(bool allEnabled, List<Row> rows, List<string> openedOrder)
        {
            AllEnabled = allEnabled;
            _rows = rows;
            _openedOrder = openedOrder;
        }

        /// <summary>True when "All enabled servers" is selected (it includes servers added later).</summary>
        public bool AllEnabled { get; set; }

        public IReadOnlyList<Row> Rows => _rows;

        public int TickedCount => _rows.Count(r => r.Ticked);

        public bool AllTicked => _rows.Count > 0 && _rows.All(r => r.Ticked);

        /// <summary>The select-all checkbox.</summary>
        public void SetAll(bool ticked)
        {
            foreach (var r in _rows) r.Ticked = ticked;
        }

        /// <summary>Seeds the picker from a task's targets and the enabled connections.</summary>
        public static ScheduledTaskTargetPicker For(TaskTargets targets, IEnumerable<ServerConnection> enabledConnections)
        {
            ArgumentNullException.ThrowIfNull(targets);
            var declared = new List<string>();
            foreach (var conn in enabledConnections ?? Enumerable.Empty<ServerConnection>())
                foreach (var s in conn.GetServerList())
                {
                    var server = (s ?? string.Empty).Trim();
                    if (server.Length == 0) continue;
                    if (declared.Exists(d => ScheduledTaskEngine.IsSameServer(d, server))) continue;
                    declared.Add(server);
                }

            var members = targets.AllEnabled ? new List<string>() : targets.Servers.ToList();
            var rows = new List<Row>();
            foreach (var server in declared)
            {
                var member = members.FirstOrDefault(m => ScheduledTaskEngine.IsSameServer(server, m));
                rows.Add(new Row(server, unowned: false, member));
            }
            foreach (var member in members)
            {
                if (rows.Exists(r => r.Member == member)) continue;   // matched a declared row above
                rows.Add(new Row(member, unowned: true, member));
            }
            return new ScheduledTaskTargetPicker(targets.AllEnabled, rows, members);
        }

        /// <summary>Why the current state may not be saved, or null when it may.</summary>
        public string? Refusal => !AllEnabled && TickedCount == 0 ? NothingTickedRefusal : null;

        /// <summary>
        /// The targets to save. All enabled servers -> <see cref="TaskTargets.All"/>. Chosen -> the
        /// members the task was opened with that are still ticked, in their saved order and spelling,
        /// then any newly ticked rows in grid order. Throws when <see cref="Refusal"/> is not null:
        /// the caller must refuse first.
        /// </summary>
        public TaskTargets ToTargets()
        {
            if (Refusal != null) throw new InvalidOperationException(Refusal);
            if (AllEnabled) return TaskTargets.All();

            var chosen = new List<string>();
            foreach (var member in _openedOrder)
            {
                var row = _rows.FirstOrDefault(r => r.Member == member);
                if (row != null && row.Ticked) chosen.Add(member);
            }
            foreach (var row in _rows)
                if (row.Ticked && row.Member == null) chosen.Add(row.Server);
            return TaskTargets.Chosen(chosen);
        }
    }
}
