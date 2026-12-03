/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using System.Threading.Tasks;

namespace SQLTriage.Data.Services
{
    public interface IServerContextService
    {
        string? CurrentServerId { get; }
        string CurrentDatabase { get; }
        event Action? OnServerChanged;
        event Action? OnDatabaseChanged;
        /// <summary>
        /// Front door by connection-record id. Takes the caller's
        /// <see cref="SQLTriage.Data.ConnectionRetargetGrant"/> because the write it makes lands on
        /// a SINGLETON — see <see cref="SQLTriage.Data.ConnectionRetargetGrant"/> for why the
        /// decision travels with the call instead of being checked here.
        /// </summary>
        Task<SQLTriage.Data.ConnectionRetargetOutcome> SetServerAsync(
            string? serverId, SQLTriage.Data.ConnectionRetargetGrant grant);

        /// <summary>
        /// THE ONE WRITE of the application's selection by server name (INV-1): sets the owning record
        /// AND the instance, or refuses both. See <see cref="ServerContextService.SelectInstanceAsync"/>.
        /// </summary>
        Task<SQLTriage.Data.ConnectionRetargetOutcome> SelectInstanceAsync(
            string? serverName, SQLTriage.Data.ConnectionRetargetGrant grant);

        /// <summary>
        /// The single first-load establish: when the process has no current server, the first enabled
        /// record that lists a server becomes it. Never moves a selection that exists.
        /// </summary>
        Task<SQLTriage.Data.ConnectionRetargetOutcome> EstablishAsync();

        /// <summary>
        /// Orchestrator ruling R1 (2026-10-15): one visible selector per page. True while a page on this
        /// circuit renders a page-scope <c>ServerSelector</c>; the layout's Global selector then hides.
        /// </summary>
        bool PageOwnsSelector { get; }
        event Action? OnPageSelectorChanged;
        /// <summary>A page-scope ServerSelector calls this when it initialises ...</summary>
        void ClaimPageSelector();
        /// <summary>... and this when it is disposed.</summary>
        void ReleasePageSelector();

        Task SetDatabaseAsync(string database);
    }

    public class ServerContextService : IServerContextService
    {
        // The selector writes here, and the actual query connection
        // (SqlServerConnectionFactory.GetCurrentConnectionString) reads GlobalInstanceSelector and
        // ServerConnectionManager.CurrentServer. This service is the single front door for both, so
        // the selector, the factory and every page that reads the selection name the same server.
        private readonly IServerConnectionManager _connectionManager;
        private readonly SQLTriage.Data.GlobalInstanceSelector _instanceSelector;

        /// <summary>
        /// Both edges of the selection are SINGLETONS and this service is scoped, so the lock that keeps
        /// the pair together is static: two circuits selecting at once can never leave one circuit's
        /// record paired with the other circuit's instance.
        /// </summary>
        private static readonly object SelectionLock = new();

        public ServerContextService(
            IServerConnectionManager connectionManager, SQLTriage.Data.GlobalInstanceSelector instanceSelector)
        {
            _connectionManager = connectionManager;
            _instanceSelector = instanceSelector ?? throw new ArgumentNullException(nameof(instanceSelector));
        }

        public string? CurrentServerId { get; private set; }
        public string CurrentDatabase { get; private set; } = "master";

        public event Action? OnServerChanged;
        public event Action? OnDatabaseChanged;

        /// <summary>
        /// Asks the manager first and only records what it accepted.
        ///
        /// <para><b>The order is the point.</b> This service is AddScoped and its
        /// <see cref="CurrentServerId"/> is what the selector RENDERS, while the connection the queries
        /// actually use is the manager's singleton. Writing this field before knowing whether the
        /// manager took the write is how a control comes to show a server the application is not
        /// connected to. On a refusal this adopts whatever actually holds, so the picker states the
        /// truth rather than the request.</para>
        ///
        /// <para><b>By record id, kept paired (INV-1).</b> An authorised write of a record also points
        /// the instance at that record's first server, so the two edges never name different servers.
        /// An establish (<see cref="SQLTriage.Data.ConnectionRetargetGrant.Establish"/>) leaves the
        /// instance unset: <see cref="SQLTriage.Data.GlobalInstanceSelector"/> refuses an establish by
        /// design, and an unset instance resolves to the current record's first server everywhere.</para>
        /// </summary>
        public Task<SQLTriage.Data.ConnectionRetargetOutcome> SetServerAsync(
            string? serverId, SQLTriage.Data.ConnectionRetargetGrant grant)
        {
            SQLTriage.Data.ConnectionRetargetOutcome outcome;
            lock (SelectionLock)
            {
                if (grant.Kind != SQLTriage.Data.ConnectionRetargetKind.Authorised)
                {
                    outcome = _connectionManager.SetCurrentServer(serverId, grant);
                }
                else if (string.IsNullOrEmpty(serverId))
                {
                    outcome = _connectionManager.SetCurrentServer(null, grant);
                    if (outcome.Applied) _instanceSelector.SetSelectedInstance(null, grant);
                }
                else
                {
                    var record = _connectionManager.GetEnabledConnections()
                        .FirstOrDefault(c => string.Equals(c.Id, serverId, StringComparison.Ordinal));
                    var first = record?.GetServerList().FirstOrDefault();
                    outcome = record == null || first == null
                        ? SQLTriage.Data.ConnectionRetargetOutcome.Refuse(
                            _connectionManager.CurrentServer?.Id,
                            "That saved connection is not enabled or lists no server, so the selection was left as it is.")
                        : SelectLocked(record, first, grant);
                }
            }

            Adopt(outcome, serverId);
            return Task.FromResult(outcome);
        }

        /// <summary>
        /// THE ONE WRITE OF THE APPLICATION'S SELECTION (INV-1, lane one-instance-selector-scales-to-many,
        /// 2026-10-15). The selection is the PAIR (<see cref="SQLTriage.Data.GlobalInstanceSelector.SelectedInstance"/>,
        /// <see cref="IServerConnectionManager.CurrentServer"/>) and the two never disagree: this method
        /// finds the enabled record that owns <paramref name="serverName"/>
        /// (<see cref="SQLTriage.Data.SelectedServerResolver.TargetFor"/>), sets that record as the current
        /// server and then the record's own spelling as the instance, under one process-wide lock, or it
        /// refuses BOTH. A name no enabled record lists (a SQLWATCH <c>sql_instance</c>, an
        /// <c>@@SERVERNAME</c>, the literal "ALL") is never written. Only an
        /// <see cref="SQLTriage.Data.ConnectionRetargetKind.Authorised"/> grant moves it; the one selector
        /// (<c>Components/Shared/ServerSelector.razor</c>, Global mode) asks for <c>execute_checks</c>.
        ///
        /// <para><b>The guard is <c>InstanceSelectionCensusTests</c></b>: from the compiled IL, every caller
        /// of <c>GlobalInstanceSelector.SetSelectedInstance</c>, <c>ServerConnectionManager.SetCurrentServer</c>
        /// and <c>IServerContextService.SetServerAsync</c> must be on its allow-set, so a page that writes
        /// one edge on its own goes red; the same class's behaviour cases run this method (refuse both,
        /// unowned name refused, the pair agrees).</para>
        /// </summary>
        public Task<SQLTriage.Data.ConnectionRetargetOutcome> SelectInstanceAsync(
            string? serverName, SQLTriage.Data.ConnectionRetargetGrant grant)
        {
            SQLTriage.Data.ConnectionRetargetOutcome outcome;
            lock (SelectionLock)
            {
                var held = _connectionManager.CurrentServer?.Id;
                var name = serverName?.Trim();
                if (grant.Kind != SQLTriage.Data.ConnectionRetargetKind.Authorised)
                {
                    outcome = SQLTriage.Data.ConnectionRetargetOutcome.Refuse(held,
                        grant.Permission is null
                            ? "Changing the server this application is connected to requires authorisation."
                            : "Changing the server this application is connected to requires authorisation for "
                              + grant.Permission + ".");
                }
                else if (string.IsNullOrEmpty(name) || string.Equals(name, "ALL", StringComparison.OrdinalIgnoreCase))
                {
                    outcome = SQLTriage.Data.ConnectionRetargetOutcome.Refuse(held,
                        "Pick one server. The application is connected to one server at a time.");
                }
                else
                {
                    var target = SQLTriage.Data.SelectedServerResolver.TargetFor(
                        _connectionManager.GetEnabledConnections(), name);
                    outcome = target == null
                        ? SQLTriage.Data.ConnectionRetargetOutcome.Refuse(held,
                            name + " is not in any enabled saved connection, so the selection was left as it is.")
                        : SelectLocked(target.Record, target.Server, grant);
                }
            }

            Adopt(outcome, outcome.CurrentServerId);
            return Task.FromResult(outcome);
        }

        /// <summary>
        /// The single first-load establish (moved here from GlobalServerSelector and DashboardToolbar,
        /// which each had one). The manager verifies "no server selected yet" itself, so a second tab
        /// cannot drag the process onto its own first connection; either way this scoped service then
        /// adopts whatever holds.
        /// </summary>
        public Task<SQLTriage.Data.ConnectionRetargetOutcome> EstablishAsync()
        {
            SQLTriage.Data.ConnectionRetargetOutcome outcome;
            lock (SelectionLock)
            {
                var first = SQLTriage.Data.SelectedServerResolver.FirstWithServer(_connectionManager.GetEnabledConnections());
                outcome = first == null
                    ? SQLTriage.Data.ConnectionRetargetOutcome.Refuse(_connectionManager.CurrentServer?.Id,
                        "No enabled saved connection lists a server.")
                    : _connectionManager.SetCurrentServer(first.Record.Id, SQLTriage.Data.ConnectionRetargetGrant.Establish);
            }

            Adopt(outcome, outcome.CurrentServerId);
            return Task.FromResult(outcome);
        }

        /// <summary>Caller holds <see cref="SelectionLock"/> and an Authorised grant.</summary>
        private SQLTriage.Data.ConnectionRetargetOutcome SelectLocked(
            SQLTriage.Data.Models.ServerConnection record, string server, SQLTriage.Data.ConnectionRetargetGrant grant)
        {
            var outcome = _connectionManager.SetCurrentServer(record.Id, grant);
            if (outcome.Applied && !_instanceSelector.SetSelectedInstance(server, grant))
                throw new InvalidOperationException("The instance edge refused a grant the connection edge accepted.");
            return outcome;
        }

        /// <summary>Records what landed in this scoped service and tells this circuit.</summary>
        private void Adopt(SQLTriage.Data.ConnectionRetargetOutcome outcome, string? asked)
        {
            var landed = outcome.Applied ? asked : outcome.CurrentServerId;
            if (CurrentServerId != landed)
            {
                CurrentServerId = landed;
                // When the server changes, reset database to master
                CurrentDatabase = "master";
                OnServerChanged?.Invoke();
                OnDatabaseChanged?.Invoke();
            }
        }

        private int _pageSelectors;

        public bool PageOwnsSelector => _pageSelectors > 0;
        public event Action? OnPageSelectorChanged;

        public void ClaimPageSelector()
        {
            _pageSelectors++;
            if (_pageSelectors == 1) OnPageSelectorChanged?.Invoke();
        }

        public void ReleasePageSelector()
        {
            if (_pageSelectors == 0) return;
            _pageSelectors--;
            if (_pageSelectors == 0) OnPageSelectorChanged?.Invoke();
        }

        public Task SetDatabaseAsync(string database)
        {
            if (CurrentDatabase != database)
            {
                CurrentDatabase = database;
                OnDatabaseChanged?.Invoke();
            }
            return Task.CompletedTask;
        }
    }
}
