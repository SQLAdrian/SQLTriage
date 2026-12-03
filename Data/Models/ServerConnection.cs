/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using SQLTriage.Data;

namespace SQLTriage.Data.Models
{
    public class ServerConnection
    {
        [JsonPropertyName("Id")]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// The servers this record covers, as the user typed them: possibly a LIST (newline, semicolon or
        /// comma separated). INVARIANT: never hand this to <see cref="GetConnectionString(string,string)"/>
        /// or any other connection builder. Go through <see cref="GetServerList"/> or
        /// <c>SelectedServerResolver</c>, so each connection string names exactly one server.
        /// ServerListConnectionCensusTests enforces it from the compiled IL.
        /// </summary>
        [JsonPropertyName("ServerNames")]
        public string ServerNames { get; set; } = string.Empty;

        private string _database = "master";

        /// <summary>
        /// The database pages read for this record. R11 (lane bundle-licence-seats): on a trimmed work view
        /// (<see cref="IsMonitoringView"/>, cut from a live record by ServerConnectionManager) a write here ALSO reaches the live
        /// record it was cut from, so the Query Store database a page sets through <c>CurrentServer.Database</c> persists
        /// exactly as it did when CurrentServer was the live record. Only this field passes through; a view is never saved.
        /// Guard: FreeTierWorkableServersTests.The_current_server_is_the_work_view_and_its_database_write_reaches_the_record.
        /// </summary>
        [JsonPropertyName("Database")]
        public string Database
        {
            get => _database;
            set
            {
                _database = value;
                if (MonitoringViewOf is { } live) live.Database = value;
            }
        }

        [JsonPropertyName("HasSqlWatch")]
        public bool HasSqlWatch { get; set; } = false;

        [JsonPropertyName("UseWindowsAuthentication")]
        public bool UseWindowsAuthentication { get; set; } = true;

        [JsonPropertyName("AuthenticationType")]
        public string? AuthenticationType { get; set; }

        [JsonIgnore]
        public string EffectiveAuthType => AuthenticationType
            ?? (UseWindowsAuthentication ? AuthenticationTypes.Windows : AuthenticationTypes.SqlServer);

        /// <summary>
        /// Validates if the connection has all required credentials for the selected authentication type.
        /// Returns null if valid, or an error message if invalid.
        /// </summary>
        public string? ValidateCredentials()
        {
            if (EffectiveAuthType == AuthenticationTypes.SqlServer)
            {
                if (string.IsNullOrWhiteSpace(Username))
                {
                    return "Username is required for SQL Server Authentication";
                }
                if (string.IsNullOrEmpty(GetDecryptedPassword()))
                {
                    return "Password is required for SQL Server Authentication";
                }
            }
            return null;
        }

        [JsonIgnore]
        public string AuthenticationDisplay => EffectiveAuthType switch
        {
            AuthenticationTypes.EntraMFA => "Microsoft Entra MFA",
            AuthenticationTypes.SqlServer => "SQL Authentication",
            _ => "Windows Authentication"
        };

        [JsonPropertyName("Username")]
        public string? Username { get; set; }

        [JsonPropertyName("TrustServerCertificate")]
        public bool TrustServerCertificate { get; set; } = false;

        /// <summary>
        /// Why this server skips certificate checks. Null on a record that predates certificate checking
        /// (N2, 2026-09-28) or never opted in. INV-8g: only <c>ServerCertificateTrust.Grant</c> sets the flag to a
        /// constant true, and it sets this reason and <see cref="TrustServerCertificateGrantedUtc"/> with it
        /// (census: TrustServerCertificateCensusTests; decision table: ServerCertificateTrustTests).
        /// </summary>
        [JsonPropertyName("TrustServerCertificateReason")]
        public string? TrustServerCertificateReason { get; set; }

        /// <summary>When an operator granted certificate trust (UTC). Null on a legacy or untrusted record.</summary>
        [JsonPropertyName("TrustServerCertificateGrantedUtc")]
        public DateTime? TrustServerCertificateGrantedUtc { get; set; }

        /// <summary>True for a pre-N2 record that trusts every certificate with no recorded grant. Listed by the
        /// legacy-trust notice on the Servers page until an operator acknowledges it.</summary>
        [JsonIgnore]
        public bool TrustIsLegacy => TrustServerCertificate && TrustServerCertificateGrantedUtc is null;

        /// <summary>
        /// The ONE fallback record for a server name with no stored record: Windows authentication, certificate
        /// checked (TrustServerCertificate false), a 15 second connect timeout. Callers build the connection string
        /// with <c>GetConnectionString(serverName, "master")</c>. INV-8g: there is no raw
        /// <c>TrustServerCertificate=true</c> fallback string anywhere (TrustServerCertificateCensusTests).
        /// </summary>
        public static ServerConnection ForUnregistered(string serverName) => new()
        {
            ServerNames = serverName ?? string.Empty,
            UseWindowsAuthentication = true,
            AuthenticationType = AuthenticationTypes.Windows,
            ConnectionTimeout = 15,
        };

        /// <summary>
        /// The STORED form of the SQL login password: protected by <see cref="CredentialProtector"/>, never plain text
        /// once it can reach a settings store.
        /// <para><b>THE RULE</b> (lane onboarding-stores-plaintext-sql-password): a NEW secret is written only through
        /// <see cref="SetPassword"/>, which protects it first and throws before it assigns. The only other writers are a
        /// COPY of another record's stored value, and the memory-only CLI factory, whose objects never reach a save.
        /// Every direct write of this setter in product code is enumerated from the compiled IL and classified in
        /// <c>SQLTriage.Tests.ServerConnectionPasswordWriteCensusTests</c>; an unregistered writer turns it red.</para>
        /// </summary>
        [JsonPropertyName("Password")]
        public string? Password { get; set; }

        /// <summary>
        /// Protects <paramref name="plainTextPassword"/> and stores the protected form in
        /// <see cref="Password"/>. A null or empty input clears it.
        ///
        /// <para><b>A password that cannot be protected is never stored</b> (lane sweep2-sec1).
        /// <see cref="CredentialProtector.Encrypt"/> throws <see cref="CredentialProtectionException"/>,
        /// and this method lets it through BEFORE the assignment, so <see cref="Password"/> keeps the
        /// value it had. Until then a failure stored a CurrentUser-scoped value, or "", in its place.
        /// Every caller is classified, interactive or background, in
        /// <c>CredentialProtectionCallerCensusTests</c>.</para>
        /// </summary>
        /// <exception cref="CredentialProtectionException">The password could not be protected on this machine.</exception>
        public void SetPassword(string? plainTextPassword)
        {
            if (string.IsNullOrEmpty(plainTextPassword))
            {
                Password = null;
                return;
            }
            // Computed first, assigned second: when this throws, nothing below runs.
            var protectedPassword = CredentialProtector.Encrypt(plainTextPassword);
            Password = protectedPassword;
        }

        /// <summary>
        /// THE save-time password rule of the Servers page's add/edit dialog (lane servers-edit-save-drops-password-and-hassqlwatch).
        /// Call it AFTER the dialog's auth choice is written to <see cref="AuthenticationType"/>. In this order:
        /// (1) the effective auth type is not SQL Server: the stored password is cleared, whatever was typed, because only
        /// the SQL Server arm of <c>GetConnectionString(string, string)</c> uses it and <c>CredentialPorter.Export</c> would otherwise
        /// carry a dead password out; (2) a typed non-empty password replaces the stored one; (3) otherwise the stored
        /// (protected) password is kept. Tests: <c>SQLTriage.Tests.ServerConnectionCloneCensusTests</c> (edit and add
        /// paths through the real manager and a reload from disk).
        /// </summary>
        /// <exception cref="CredentialProtectionException">From <see cref="SetPassword"/>: the typed password could not be
        /// protected; <see cref="Password"/> keeps the value it had. Registered as a pass-through in
        /// <c>CredentialProtectionCallerCensusTests</c>.</exception>
        public void ApplyDialogPassword(string? typedPassword)
        {
            if (EffectiveAuthType != AuthenticationTypes.SqlServer)
            {
                SetPassword(null);
                return;
            }
            if (!string.IsNullOrEmpty(typedPassword))
                SetPassword(typedPassword);
        }

        public string GetDecryptedPassword() => CredentialProtector.Decrypt(Password);

        [JsonPropertyName("MultiSubnetFailover")]
        public bool MultiSubnetFailover { get; set; } = false;

        [JsonPropertyName("ConnectionTimeout")]
        // 10s: a genuinely-dead/unreachable server should fail fast (~10s), not hang the
        // operator. Connect timeout only (query/command timeouts are governed separately).
        // The assessment connect is a SINGLE attempt — a failure surfaces via RunAssessment's
        // friendly-failure catch (not a retry); dashboard queries separately retry through the
        // resilience pipeline. Keep this short so dead servers fail fast rather than inflating it.
        public int ConnectionTimeout { get; set; } = 10;

        [JsonPropertyName("LastConnected")]
        public DateTime? LastConnected { get; set; }

        [JsonPropertyName("IsConnected")]
        public bool IsConnected { get; set; }

        /// <summary>
        /// True only when <see cref="IsConnected"/>, <see cref="SuccessfulServers"/> and
        /// <see cref="LastConnected"/> were written by a probe in THIS process.
        /// <para>
        /// pages-r1-03: all three fields persist to server-connections.json and survive a restart,
        /// and the tray row, the /servers hero and the per-connection card rendered them as
        /// CURRENT. Proved on this box at hunt time: a store carrying IsConnected:true with
        /// LastConnected 39 days earlier painted a green "connected" card for an instance whose
        /// SQL service was stopped, with no timestamp anywhere on it. Deliberately [JsonIgnore] -
        /// a value read back from disk is the record of an old probe, so it must load as false.
        /// </para>
        /// </summary>
        [JsonIgnore]
        public bool StatusMeasuredThisSession { get; set; }

        [JsonPropertyName("SuccessfulServers")]
        public List<string> SuccessfulServers { get; set; } = new();

        [JsonPropertyName("IsEnabled")]
        public bool IsEnabled { get; set; } = true;

        [JsonPropertyName("Environment")]
        public string? Environment { get; set; }

        [JsonPropertyName("Tags")]
        public List<string> Tags { get; set; } = new();

        /// <summary>
        /// Per-connection opt-in for reporting urgent events (outage, recovery, critical alert) to
        /// the client portal. Adrian's ruling 2026-07-31: this is OPT-IN, per connection, and the
        /// default is OFF — an estate that adds a server does not thereby start telling a client
        /// about it.
        ///
        /// <para>Backwards compatible by construction: the property is absent from every
        /// server-connections.json written before this shipped, and an absent JSON property leaves
        /// the CLR default (false). An existing install therefore reports nothing until an operator
        /// turns a connection on, which is the safe direction.</para>
        ///
        /// <para>This flag gates EMISSION only. Health polling, the up/down dashboards and alert
        /// evaluation run for every enabled connection regardless — a client-reporting preference
        /// must never quietly stop the DBA's own instruments.</para>
        /// </summary>
        [JsonPropertyName("PortalUrgentEvents")]
        public bool PortalUrgentEvents { get; set; } = false;

        /// <summary>
        /// Opt-in (lane change-plan-4, brief I1/R2): change plan checks may read the SHAPE of large text columns in the
        /// plan's databases (longest value length, share of empty values) on every server of this connection. Default
        /// OFF; an absent JSON property is OFF. Not exported by <c>CredentialPorter</c>: consent is given again on a new
        /// install. Read at ONE place, the entry of the guarded profiling reader (change-plan scope, full edition only).
        /// </summary>
        [JsonPropertyName("ProfileData")]
        public bool ProfileData { get; set; } = false;

        /// <summary>
        /// Opt-in (lane change-plan-4, brief I1/R2, H8): change plan checks may create a short, capped Extended Events
        /// session on every server of this connection. Default OFF; an absent JSON property is OFF. It is one of two keys:
        /// the session also needs No-Pants mode on at check time. Read at ONE place, the entry of
        /// <c>SQLTriage.Data.Services.GuardedCapture.XeCaptureSession.StartAsync</c>. Not exported by <c>CredentialPorter</c>.
        /// </summary>
        [JsonPropertyName("XeCapture")]
        public bool XeCapture { get; set; } = false;

        /// <summary>
        /// THE edit copy (lane change-plan-4, brief R3/M5): the Servers page's edit dialog edits this copy and
        /// <c>ServerConnectionManager.UpdateConnection</c> stores it WHOLE, so a property this method does not copy is
        /// reset to its default by every edit-save. INVARIANT: it copies EVERY [JsonPropertyName] property. Census:
        /// <c>SQLTriage.Tests.ServerConnectionCloneCensusTests.Every_json_property_is_carried_by_CloneForEdit_or_named_with_a_reason</c>
        /// sets each one and goes RED for one that is neither copied here nor on its NotCopied list with a reason; that
        /// list is empty since lane servers-edit-save-drops-password-and-hassqlwatch, which added Password, HasSqlWatch
        /// and MultiSubnetFailover (each was reset by every edit-save before it).
        /// <para><see cref="Password"/> is copied in its PROTECTED form and stays on the server: the dialog's password box
        /// binds a separate empty field, never this one, so the stored value is never rendered to the browser. Copying it
        /// is what keeps a saved SQL password across an edit where nothing was typed; <see cref="ApplyDialogPassword"/>
        /// then replaces it with a typed one, or clears it when the saved auth type does not use it.</para>
        /// </summary>
        public ServerConnection CloneForEdit() => new()
        {
            Id = Id,
            ServerNames = ServerNames,
            Database = Database,
            HasSqlWatch = HasSqlWatch,
            UseWindowsAuthentication = UseWindowsAuthentication,
            AuthenticationType = AuthenticationType,
            Username = Username,
            Password = Password,
            MultiSubnetFailover = MultiSubnetFailover,
            TrustServerCertificate = TrustServerCertificate,
            TrustServerCertificateReason = TrustServerCertificateReason,
            TrustServerCertificateGrantedUtc = TrustServerCertificateGrantedUtc,
            ConnectionTimeout = ConnectionTimeout,
            IsConnected = IsConnected,
            IsEnabled = IsEnabled,
            Environment = Environment,
            PortalUrgentEvents = PortalUrgentEvents,
            ProfileData = ProfileData,
            XeCapture = XeCapture,
            Tags = new List<string>(Tags ?? new List<string>()),
            SuccessfulServers = new List<string>(SuccessfulServers ?? new List<string>()),
            LastConnected = LastConnected,
            // M2: a copy of a trimmed work view is still a view, so it is still refused on save.
            IsMonitoringView = IsMonitoringView,
        };

        /// <summary>
        /// M2 (lane bundle-licence-seats): true on a TRIMMED copy that ServerConnectionManager's work view returns when a
        /// record holds both a server the seat rule admits and one it refuses (the copy lists only the admitted ones).
        /// AddConnection and UpdateConnection refuse such a copy, so a view is never written back over the whole record.
        /// Never serialised. Guard: FreeTierWorkableServersTests.A_trimmed_view_is_never_written_back.
        /// </summary>
        [JsonIgnore]
        public bool IsMonitoringView { get; internal set; }

        /// <summary>R11: the live record a trimmed work view was cut from (set by ServerConnectionManager's work view only;
        /// null on every live record and on <see cref="CloneForEdit"/> copies, so an edit copy never writes through). Internal
        /// and never serialised; only <see cref="Database"/> passes through it.</summary>
        [JsonIgnore]
        internal ServerConnection? MonitoringViewOf { get; set; }

        public int GetServerCount() => GetServerList().Count;

        /// <summary>
        /// The addresses this connection covers. Splitting is delegated to
        /// <see cref="SQLTriage.Data.Services.ServerAddress.SplitList"/> — 2026-07-21: this used to
        /// split on ',' alongside newline/semicolon, which severed "host\instance,port" into a host
        /// AND a bare port. Because this method feeds ConnectionManager.GetEnabledServerNames, the
        /// port half then propagated estate-wide as a SERVER: it drew its own /dba health card
        /// scoring Resource 0/100, and it entered the /cio equal-weight estate mean, which is how a
        /// one-server estate reported "Equal-weight mean across 4 assessed servers" at 38/Critical
        /// while the single real server read 76/Healthy.
        /// </summary>
        public List<string> GetServerList() =>
            SQLTriage.Data.Services.ServerAddress.SplitList(ServerNames)
                .Select(s => ValidateServerName(s))  // Validate and sanitize each server name
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();

        /// <summary>
        /// Validates a server name. Uses a *whitelist* of legal SQL Server
        /// host/instance characters — alphanumeric, dot (FQDN separator),
        /// backslash (instance separator), dash, underscore, and BOTH port
        /// separators — colon and comma. Anything else is dropped.
        ///
        /// The comma was added 2026-07-21. Until then GetServerList split on
        /// ',' before calling here, so a comma never reached this whitelist;
        /// now that an address arrives whole, omitting ',' would silently weld
        /// "SQL01,56510" into "SQL0156510" — a worse failure than the split it
        /// replaced. Comma is legal SQL Server addressing syntax and belongs here.
        ///
        /// Previously this used a blacklist of strings like "sp_", "xp_",
        /// "@@", "--" etc. and called `.Replace(...)` for each. That
        /// corrupted legitimate names — `SP-SQL01` became `-SQL01`,
        /// `db.master.contoso.com` became `db..contoso.com`, and any host
        /// with `--` in it was silently mutilated. The blacklist was also
        /// the wrong defence for SQL injection: server names flow into
        /// connection strings, not query text, so the right protection is
        /// the SqlConnectionStringBuilder, which we use elsewhere — not
        /// string-mangling at parse time.
        /// </summary>
        private static string ValidateServerName(string serverName)
        {
            if (string.IsNullOrWhiteSpace(serverName))
                return string.Empty;

            // Limit length
            if (serverName.Length > 100)
                serverName = serverName.Substring(0, 100);

            // Whitelist: keep only characters that legitimately appear in a
            // SQL Server host or named-instance specifier. Drop everything
            // else silently — this protects against newlines, control chars,
            // and paste-from-Word artefacts without mangling valid names.
            var sb = new System.Text.StringBuilder(serverName.Length);
            foreach (var c in serverName)
            {
                if (char.IsLetterOrDigit(c) ||
                    c == '.' || c == '\\' || c == '-' || c == '_' || c == ':' || c == ',')
                {
                    sb.Append(c);
                }
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// A connection string for ONE server with this record's credentials, in <c>master</c>.
        ///
        /// <para>Both single-argument builders used to choose <c>HasSqlWatch ? "SQLWATCH" : "master"</c>, so every
        /// parameterless <c>CreateConnection()</c> of a record saved with HasSqlWatch=true opened SQLWATCH at login,
        /// with no check that the instance has it or that this login can open it: an 18456 state 38 line in the
        /// client's error log on each open (lane dashboards-sqlwatch-absent-db, I1 and critic C2). They now name
        /// <c>master</c>, which every login can open. SQLWATCH is opened only through
        /// <c>OptionalDatabaseGuard</c>; <c>OptionalDatabaseOpenCensusTests</c> holds that.</para>
        /// </summary>
        public string GetConnectionString(string serverName) => GetConnectionString(serverName, "master");

        /// <summary>The dashboard's connection string for ONE server, in <c>master</c>; see <see cref="GetConnectionString(string)"/>.</summary>
        public string GetConnectionStringForDashboard(string serverName) => GetConnectionString(serverName, "master");

        /// <summary>
        /// A connection string for ONE server with this record's credentials. <paramref name="serverName"/>
        /// must be one entry of <see cref="GetServerList"/>, never <see cref="ServerNames"/> itself: a list
        /// becomes a data source that reaches no server (ServerListConnectionCensusTests). The credentials
        /// are applied to whatever name is passed, so a caller must not look a record up by a bare name.
        /// </summary>
        public string GetConnectionString(string serverName, string database)
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
            {
                DataSource = serverName,
                InitialCatalog = database,
                ConnectTimeout = ConnectionTimeout,
                PersistSecurityInfo = false,
                TrustServerCertificate = TrustServerCertificate,
                MultiSubnetFailover = MultiSubnetFailover,
                ApplicationName = "SQLTriage",
                Pooling = true,
                MaxPoolSize = 100,
                MinPoolSize = 0
            };

            switch (EffectiveAuthType)
            {
                case AuthenticationTypes.EntraMFA:
                    builder.IntegratedSecurity = false;
                    builder.Authentication = Microsoft.Data.SqlClient.SqlAuthenticationMethod.ActiveDirectoryInteractive;
                    if (!string.IsNullOrWhiteSpace(Username))
                        builder.UserID = Username;
                    break;

                case AuthenticationTypes.SqlServer:
                    // Validate SQL Server authentication credentials
                    if (string.IsNullOrWhiteSpace(Username))
                    {
                        throw new SQLTriage.Data.Services.AuthoredInvalidOperationException("Username is required for SQL Server Authentication. " +
                            "Please either: 1) Enable Windows Authentication, or 2) Enter a Username for SQL Server Authentication.");
                    }
                    builder.IntegratedSecurity = false;
                    builder.UserID = Username;
                    builder.Password = GetDecryptedPassword();
                    break;

                default:
                    builder.IntegratedSecurity = true;
                    break;
            }

            return builder.ConnectionString;
        }
    }
}
