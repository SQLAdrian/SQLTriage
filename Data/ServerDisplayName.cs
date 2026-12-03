/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// THE ONE NAME a server is shown by (INV-4, lane one-instance-selector-scales-to-many, 2026-10-15).
    ///
    /// <para><b>The rule.</b> A server is labelled with the entry its saved connection record lists
    /// (<see cref="ServerConnection.GetServerList"/>), spelled the way the record spells it, with the
    /// bare default-instance name <c>.</c> shown as <c>(local)</c>. Every selector, header and
    /// "connected to" label calls <see cref="For"/>; nothing splits <c>ServerNames</c> itself (the
    /// toolbar's old <c>Split('\n', ',')[0]</c> missed <c>;</c> and cut a <c>SQL01,56510</c> port off).</para>
    ///
    /// <para><b>Aliases are not merged.</b> <c>.\NEW2022</c>, <c>MSI\NEW2022</c> and
    /// <c>localhost\NEW2022</c> are three registrations; each keeps its own spelling. What the server
    /// reports about itself (<c>@@SERVERNAME</c>, a SQLWATCH <c>sql_instance</c>) is only ever secondary
    /// text, through <see cref="ReportsAs"/>. Guarded by <c>ServerDisplayNameTests</c>.</para>
    /// </summary>
    public static class ServerDisplayName
    {
        /// <summary>The label of the bare default instance <c>.</c>.</summary>
        public const string Local = "(local)";

        /// <summary>What a selection with no server shows.</summary>
        public const string None = "(none selected)";

        /// <summary>
        /// The canonical label of <paramref name="server"/> as <paramref name="record"/> registers it.
        /// When the record lists the server (ignoring case) the record's own spelling wins; when
        /// <paramref name="server"/> is blank the record's first server is used; otherwise the name is
        /// shown as given. A blank result is <see cref="None"/>.
        /// </summary>
        public static string For(ServerConnection? record, string? server)
        {
            var name = server?.Trim();
            if (record != null)
            {
                var list = record.GetServerList();
                if (string.IsNullOrEmpty(name))
                    name = list.FirstOrDefault();
                else
                {
                    var declared = list.FirstOrDefault(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase));
                    if (declared != null) name = declared;
                }
            }
            return Label(name);
        }

        /// <summary>The display form of one registered name: <c>.</c> is <see cref="Local"/>.</summary>
        public static string Label(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return None;
            var trimmed = name.Trim();
            return trimmed == "." ? Local : trimmed;
        }

        /// <summary>
        /// The label of the application's selection: the owner of <paramref name="selectedInstance"/>
        /// among <paramref name="records"/> when one lists it, else <paramref name="current"/>'s first
        /// server. The same pair <c>SqlServerConnectionFactory.GetCurrentConnectionString</c> resolves.
        /// </summary>
        public static string ForSelection(IEnumerable<ServerConnection>? records, ServerConnection? current, string? selectedInstance)
        {
            var owner = SelectedServerResolver.OwnerOf(records, selectedInstance);
            if (owner != null) return For(owner, selectedInstance);
            return current == null ? None : For(current, null);
        }

        /// <summary>
        /// Secondary text for a name the server reports about itself, e.g. "reports as MSI\NEW2022".
        /// Null when it is blank or the same name (ignoring case) as the canonical label.
        /// </summary>
        public static string? ReportsAs(string canonical, string? reported)
        {
            if (string.IsNullOrWhiteSpace(reported)) return null;
            var r = reported.Trim();
            return string.Equals(r, canonical, StringComparison.OrdinalIgnoreCase) ? null : "reports as " + r;
        }
    }
}
