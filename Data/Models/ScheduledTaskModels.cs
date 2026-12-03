/* In the name of God, the Merciful, the Compassionate */

using System.Text.Json.Serialization;

namespace SQLTriage.Data.Models
{
    public class ScheduledTasksFile
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0";

        [JsonPropertyName("tasks")]
        public List<ScheduledTaskDefinition> Tasks { get; set; } = new();
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ScheduleType
    {
        Daily,
        Weekly,
        Monthly,
        CustomInterval
    }

    public class TaskSchedule
    {
        [JsonPropertyName("type")]
        public ScheduleType Type { get; set; } = ScheduleType.Daily;

        /// <summary>Time of day in HH:mm format (local time).</summary>
        [JsonPropertyName("timeOfDay")]
        public string TimeOfDay { get; set; } = "02:00";

        /// <summary>Day of week for Weekly schedule.</summary>
        [JsonPropertyName("dayOfWeek")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public DayOfWeek? DayOfWeek { get; set; }

        /// <summary>Day of month (1-28) for Monthly schedule.</summary>
        [JsonPropertyName("dayOfMonth")]
        public int? DayOfMonth { get; set; }

        /// <summary>Interval in minutes for CustomInterval schedule.</summary>
        [JsonPropertyName("intervalMinutes")]
        public int? IntervalMinutes { get; set; }
    }

    public class TaskOutputOptions
    {
        [JsonPropertyName("exportCsv")]
        public bool ExportCsv { get; set; }

        [JsonPropertyName("uploadToAzureBlob")]
        public bool UploadToAzureBlob { get; set; }

        [JsonPropertyName("sendEmail")]
        public bool SendEmail { get; set; }
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum TaskType
    {
        SqlQuery,

        /// <summary>
        /// Runs the full enabled-check assessment against the target server(s) — the
        /// recurring re-scan that feeds the baseline timeline (P3). Unlike SqlQuery it
        /// ignores the Query field; the check set comes from the corpus.
        /// </summary>
        Assessment,

        /// <summary>
        /// MSP #5 — renders a branded executive/estate report (QuestPDF Executive Briefing)
        /// from the latest posture across the in-scope server(s), writes it to output\reports\,
        /// and (opt-in) emails it as a PDF attachment. Independently scheduled on its own cadence;
        /// it does NOT re-run checks and is NOT an AssessmentRunCompleted listener — it reflects
        /// whatever the most recent assessment left in the result store. Ignores the Query field.
        /// </summary>
        Report,

        /// <summary>
        /// MSP #9 — automated restore-test, VERIFYONLY-lite tier. Auto-generates a per-DB
        /// <c>RESTORE VERIFYONLY</c> for the MOST RECENT full backup of each online user database
        /// (paths read from msdb backupset⋈backupmediafamily, striped-backup safe), classifies every
        /// outcome as verify-PASSED / verify-FAILED (corrupt backup = the real recoverability signal)
        /// / verify-COULD-NOT-RUN (path unreadable, TDE cert missing, timeout) / not-supported
        /// (URL/Azure-blob), and writes a per-DB results artifact. Ignores the Query field. Opt-in:
        /// the operator must create the task. NOTE: RESTORE VERIFYONLY does NOT write an
        /// msdb.dbo.restorehistory row (empirically confirmed on SQL 2017/2022), so results are
        /// surfaced via THIS task's own execution record + the results artifact — never restorehistory.
        /// </summary>
        RestoreVerify
    }

    /// <summary>MSP #5 — which QuestPDF report a <see cref="TaskType.Report"/> task renders.
    /// Every value MUST map to a PURE-QuestPDF builder (no WebView2/PrintService path).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ReportKind
    {
        /// <summary>AssessmentPdf.BuildExecutiveBriefing — the exec-level score/posture narrative.</summary>
        ExecutiveBriefing
    }

    /// <summary>MSP #5 — config surface for a <see cref="TaskType.Report"/> task: which report and
    /// where it goes. Opt-in: a task with no recipients still writes the PDF to output\reports\ but
    /// sends no email. Content stays score/posture-level (design §4.5 — never raw query/plan text).</summary>
    public class TaskReportOptions
    {
        [JsonPropertyName("kind")]
        public ReportKind Kind { get; set; } = ReportKind.ExecutiveBriefing;

        /// <summary>Email recipients for the attached PDF. Empty = write-to-disk only (no email).</summary>
        [JsonPropertyName("recipients")]
        public List<string> Recipients { get; set; } = new();

        /// <summary>Optional company/branding line override; blank = fall back to the global report
        /// company-name setting.</summary>
        [JsonPropertyName("companyName")]
        public string CompanyName { get; set; } = string.Empty;
    }

    /// <summary>MSP #9 — config surface for a <see cref="TaskType.RestoreVerify"/> task. Lite tier:
    /// disk backups only, write-to-disk results (no email — avoids exfiltrating backup paths), opt-in.
    /// There is NO business-hours guard today — VERIFYONLY reads the backup files and can add I/O load,
    /// so schedule it off-peak (documented in the task help text). Respects CommandTimeoutSeconds per DB.</summary>
    public class TaskRestoreVerifyOptions
    {
        /// <summary>Include system databases (master/model/msdb) in the sweep. Default false —
        /// lite tier verifies ONLINE user databases (database_id &gt; 4) only.</summary>
        [JsonPropertyName("includeSystemDatabases")]
        public bool IncludeSystemDatabases { get; set; }

        /// <summary>Optional cap on how many databases to verify per server per run (0 = no cap).
        /// A guardrail for large estates so one run can't verify hundreds of backups back-to-back.</summary>
        [JsonPropertyName("maxDatabasesPerRun")]
        public int MaxDatabasesPerRun { get; set; }
    }

    public class ScheduledTaskDefinition
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("taskType")]
        public TaskType TaskType { get; set; } = TaskType.SqlQuery;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        // ── Target scope (lane sched-multi-target, 2026-09-25) ─────────────────────────────────
        // INVARIANT I-1: every product site that asks "which servers does this task cover" reads
        // ONE typed value, Targets. The two stored fields below are PRIVATE, so the compiler, not
        // a list of call sites, keeps every reader on Targets.
        // INVARIANT I-3: the file an OLDER SQLTriage reads never turns a chosen set into "All
        // Enabled Servers". A blank "serverName" on disk is written only by TaskTargets.All(); a
        // task with 0 or 2+ chosen servers writes MultiTargetSentinel into "serverName", which no
        // server matches, so an older build refuses the task instead of widening it. "serverNames"
        // is omitted when it is empty, so one-server and all-servers tasks keep today's file shape.
        // Guarded by ScheduledTaskTargetStorageTests (read rule, write rule, the downgrade proof)
        // and ScheduledTaskDefinitionCloneTests (every serialised property survives Clone()).

        /// <summary>The legacy target key: blank = all enabled servers (only ever written by
        /// <see cref="TaskTargets.All"/>), one server name, or <see cref="MultiTargetSentinel"/>.
        /// Read and written only through <see cref="Targets"/>.</summary>
        [JsonInclude, JsonPropertyName("serverName")]
        private string ServerNameOnDisk { get; set; } = string.Empty;

        /// <summary>The chosen set for a task with 0 or 2+ servers; null (key ABSENT) otherwise.
        /// Read and written only through <see cref="Targets"/>.</summary>
        [JsonInclude, JsonPropertyName("serverNames"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        private List<string>? ServerNamesOnDisk { get; set; }

        /// <summary>The value written into the legacy "serverName" key for a task with 0 or 2+
        /// chosen servers. It carries no <c>:</c> <c>,</c> <c>\</c> <c>;</c> or <c>=</c> (a
        /// <c>:</c> would read as a protocol prefix in an older SqlClient) and it reads as an
        /// explanation inside an older build's "pinned to server '...'" message and list cell.
        /// ScheduledTaskTargetStorageTests proves no local alias matches it.</summary>
        internal const string MultiTargetSentinel = "<several servers - saved by a newer SQLTriage>";

        /// <summary>Which servers this task runs against. The ONE reader and writer of the two
        /// stored target fields (see the invariant comment above).</summary>
        [JsonIgnore]
        public TaskTargets Targets
        {
            get
            {
                // Read rule. A list with a non-blank entry wins; else blank = All; else the
                // sentinel with no list = an EMPTY chosen set (refused, never widened); else One.
                if (ServerNamesOnDisk != null && ServerNamesOnDisk.Any(s => !string.IsNullOrWhiteSpace(s)))
                    return TaskTargets.Chosen(ServerNamesOnDisk);
                if (string.IsNullOrWhiteSpace(ServerNameOnDisk))
                    return TaskTargets.All();
                if (string.Equals(ServerNameOnDisk.Trim(), MultiTargetSentinel, StringComparison.Ordinal))
                    return TaskTargets.Chosen(Array.Empty<string>());
                return TaskTargets.One(ServerNameOnDisk);
            }
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                // Write rule, total: All -> ("", absent); exactly 1 -> (name, absent);
                // 0 or 2+ -> (sentinel, the list; absent when empty).
                if (value.AllEnabled)
                {
                    ServerNameOnDisk = string.Empty;
                    ServerNamesOnDisk = null;
                }
                else if (value.Servers.Count == 1)
                {
                    ServerNameOnDisk = value.Servers[0];
                    ServerNamesOnDisk = null;
                }
                else
                {
                    ServerNameOnDisk = MultiTargetSentinel;
                    ServerNamesOnDisk = value.Servers.Count == 0 ? null : value.Servers.ToList();
                }
            }
        }

        [JsonPropertyName("database")]
        public string Database { get; set; } = "master";

        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("commandTimeoutSeconds")]
        public int CommandTimeoutSeconds { get; set; } = 120;

        [JsonPropertyName("schedule")]
        public TaskSchedule Schedule { get; set; } = new();

        [JsonPropertyName("output")]
        public TaskOutputOptions Output { get; set; } = new();

        /// <summary>MSP #5 — settings for a <see cref="TaskType.Report"/> task. Ignored by other types.</summary>
        [JsonPropertyName("report")]
        public TaskReportOptions Report { get; set; } = new();

        /// <summary>MSP #9 — settings for a <see cref="TaskType.RestoreVerify"/> task. Ignored by other types.</summary>
        [JsonPropertyName("restoreVerify")]
        public TaskRestoreVerifyOptions RestoreVerify { get; set; } = new();

        [JsonPropertyName("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonPropertyName("lastModifiedAt")]
        public DateTime LastModifiedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// A deep copy: every stored field, including <see cref="Targets"/>, and fresh instances of
        /// every option object and list, so editing the copy never touches the original.
        /// INVARIANT I-4: a field added to this class or its option classes must be copied here.
        /// ScheduledTaskDefinitionCloneTests enumerates the SERIALISED property set from the
        /// store's own JSON contract and goes red when one is not copied or is shared.
        /// </summary>
        public ScheduledTaskDefinition Clone() => new()
        {
            Id = Id,
            Name = Name,
            Description = Description,
            TaskType = TaskType,
            Enabled = Enabled,
            ServerNameOnDisk = ServerNameOnDisk,
            ServerNamesOnDisk = ServerNamesOnDisk == null ? null : new List<string>(ServerNamesOnDisk),
            Database = Database,
            Query = Query,
            CommandTimeoutSeconds = CommandTimeoutSeconds,
            Schedule = new TaskSchedule
            {
                Type = Schedule.Type,
                TimeOfDay = Schedule.TimeOfDay,
                DayOfWeek = Schedule.DayOfWeek,
                DayOfMonth = Schedule.DayOfMonth,
                IntervalMinutes = Schedule.IntervalMinutes,
            },
            Output = new TaskOutputOptions
            {
                ExportCsv = Output.ExportCsv,
                UploadToAzureBlob = Output.UploadToAzureBlob,
                SendEmail = Output.SendEmail,
            },
            Report = new TaskReportOptions
            {
                Kind = Report.Kind,
                Recipients = new List<string>(Report.Recipients),
                CompanyName = Report.CompanyName,
            },
            RestoreVerify = new TaskRestoreVerifyOptions
            {
                IncludeSystemDatabases = RestoreVerify.IncludeSystemDatabases,
                MaxDatabasesPerRun = RestoreVerify.MaxDatabasesPerRun,
            },
            CreatedAt = CreatedAt,
            LastModifiedAt = LastModifiedAt,
        };
    }

    /// <summary>
    /// The servers a scheduled task covers: every enabled server (<see cref="All"/>, which also
    /// covers servers added later), or a chosen, ordered set. Built only through the factories, so
    /// the set is always trimmed, blank-free and deduplicated with the engine's own alias policy
    /// (<c>ScheduledTaskEngine.IsSameServer</c>), first declaration kept.
    /// Value equality over <see cref="AllEnabled"/> and the ORDERED <see cref="Servers"/> (a record
    /// would compare the list by reference).
    /// </summary>
    public sealed record TaskTargets
    {
        private TaskTargets(bool allEnabled, IReadOnlyList<string> servers)
        {
            AllEnabled = allEnabled;
            Servers = servers;
        }

        /// <summary>True for "All Enabled Servers": fan out over every enabled connection.</summary>
        public bool AllEnabled { get; }

        /// <summary>The chosen servers, in the chosen order. Empty when <see cref="AllEnabled"/>.</summary>
        public IReadOnlyList<string> Servers { get; }

        public static TaskTargets All() => new(true, Array.Empty<string>());

        /// <summary>One server. A blank name is an EMPTY chosen set (refused), never All.</summary>
        public static TaskTargets One(string server) => Chosen(new[] { server });

        public static TaskTargets Chosen(IEnumerable<string> servers)
        {
            var kept = new List<string>();
            foreach (var raw in servers ?? Array.Empty<string>())
            {
                var s = (raw ?? string.Empty).Trim();
                if (s.Length == 0) continue;
                if (kept.Exists(k => SQLTriage.Data.Services.ScheduledTaskEngine.IsSameServer(k, s))) continue;
                kept.Add(s);
            }
            return new(false, kept.AsReadOnly());
        }

        /// <summary>The task list's cell: "All Servers", the one name, "(no servers chosen)", or
        /// the capped, counted name list the scheduled report uses.</summary>
        public string Describe() =>
            AllEnabled ? "All Servers"
          : Servers.Count == 0 ? NoServersChosen
          : Servers.Count == 1 ? Servers[0]
          : SQLTriage.Data.Services.ScheduledTaskEngine.NameList(Servers);

        /// <summary>The label for an empty chosen set (list cell and the refusal row's server).</summary>
        public const string NoServersChosen = "(no servers chosen)";

        public bool Equals(TaskTargets? other) =>
            other is not null
            && AllEnabled == other.AllEnabled
            && Servers.SequenceEqual(other.Servers, StringComparer.Ordinal);

        public override int GetHashCode()
        {
            var h = new HashCode();
            h.Add(AllEnabled);
            foreach (var s in Servers) h.Add(s, StringComparer.Ordinal);
            return h.ToHashCode();
        }

        public override string ToString() =>
            AllEnabled ? "All()" : $"Chosen([{string.Join(", ", Servers)}])";
    }

    public class ScheduledTaskExecution
    {
        public long Id { get; set; }
        public string TaskId { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string ServerName { get; set; } = string.Empty;
        public string Status { get; set; } = "Running";
        public DateTime StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public int RowCount { get; set; }
        public string? CsvFilePath { get; set; }
        public string? BlobUri { get; set; }
        public bool EmailSent { get; set; }
        public string? ErrorMessage { get; set; }
        public double DurationSeconds { get; set; }
    }
}
