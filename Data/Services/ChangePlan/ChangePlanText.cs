/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangePlan;

/// <summary>
/// EVERY client-visible string of the change plan (lane change-plan-1-plan-from-audit, brief R7). The PDF, the .sql
/// statement, cost, rollback, verify) is the composer's (ObjectFixComposer), measured on the server.
/// </summary>
public static class ChangePlanText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── approved wording (decision 2026-10-15 10:37) ──

    public static string Title(string server) => "Change plan: " + server;

    public const string S1Summary = "1 Summary";
    public const string S2ServerAndSource = "2 Server and source";
    public const string S3Findings = "3 Findings";
    public const string S4Recommendations = "4 Recommendations, by stage";
    public const string S5PreChecks = "5 Pre-change checks";
    public const string S6Script = "6 Implementation script";
    public const string S7Rollback = "7 Rollback";
    public const string S8Verification = "8 Post-change verification";
    public const string S9Outcomes = "9 Expected outcomes";
    public const string S10Background = "10 Background";
    public const string S11Effort = "11 Effort and service";
    public const string NotCovered = "Not covered by this plan";
    public const string AppOwner = "Changes for the application owner";

    /// <summary>The mark on sections 1, 9, 10 and 11.</summary>
    public const string ForTheDba = "(for the DBA to write)";

    public static string SourceLine(DateTime auditUtc) =>
        $"SQLTriage generated this plan from an audit taken {Utc(auditUtc)}. It ran nothing on this server.";

    public const string ScriptHeader = "Not executed by SQLTriage. Review before running. Run one stage at a time.";

    public const string RefusePredates = "This audit predates change plans. Run the audit again.";

    public static string RefuseImported(string? file) =>
        $"This audit was imported from {(string.IsNullOrWhiteSpace(file) ? AnotherFile : file)}. SQLTriage did not measure it on this server.";

    // ── strings added by the builder (listed in the lane report for Adrian) ──

    public static string RefuseNoAudit(string server) => $"No audit is stored for {server}. Run the audit first.";

    public static string RefuseUnreadable(string reason) => $"The stored audit could not be read: {reason}. Run the audit again.";

    public static string NoSingleConnection(string server) => $"no single saved connection for {server}";

    public const string BackupFolderUnknown = "backup folder unknown";

    public const string Blocked = "BLOCKED";

    public const string NotYetMeasured = "not yet measured: stage 3";

    public const string Pass = "PASS";
    public const string Fail = "FAIL";

    /// <summary>A finding the audit carried no fix rows for. W3, approved by Adrian 2026-11-06 (meta
    /// about a fix class, because the audit cannot tell a check that has a composer from one that has none.</summary>
    public const string ReasonNoComposedFix = "no fix in this audit";
    public const string ReasonWithheld = "withheld in this edition";
    public const string ReasonAccepted = "accepted as a risk in this audit";
    public static string ReasonUnavailable(string line) => "composer said unavailable: " + line;

    public const string NothingInSection = "None.";

    public const string LabelServer = "Server";
    public const string LabelVersion = "Version";
    public const string LabelEdition = "Edition";
    public const string LabelAuditTime = "Audit taken";
    public const string LabelGenerated = "Plan generated";
    public const string LabelInstanceRead = "Version and edition read";

    public static string StageHeading(int stage) => stage switch
    {
        1 => "Stage 1: low risk, online",
        2 => "Stage 2: medium risk, or online only on this edition",
        _ => "Stage 3: high risk, a quiet period, or offline",
    };

    public static string StepLine(int number, string target, string checkId) => $"Step {number.ToString(Inv)}: {target} ({checkId})";

    public static string RiskLine(FixRisk risk, FixDisruption disruption) => $"Risk {RiskWord(risk)}. Disruption {DisruptionWord(disruption)}.";

    // ── fix round 1: the words for the enums, so no C# identifier reaches the client (brief R7) ──

    public const string NotSet = "not set";

    /// <summary>The pre-check's name as the plan prints it (section 5, the .sql check line). Census: ChangePlanBuilderTests.Every_enum_value_has_a_plain_phrase.</summary>
    public static string PreCheckName(FixPreconditionKind kind) => kind switch
    {
        FixPreconditionKind.DatabaseOnlineReadWrite => "Database online and read-write",
        FixPreconditionKind.EditionOffersOnline => "Edition offers online operations",
        FixPreconditionKind.CapturedValueStillCurrent => "Captured value still current",
        FixPreconditionKind.LogBackupRecent => "Log backup recent",
        FixPreconditionKind.BackupFolderKnown => "Backup folder known",
        FixPreconditionKind.DatabasesPageVerifyChecksum => "Every database uses PAGE_VERIFY CHECKSUM",
        FixPreconditionKind.TempdbVolumeRoom => "Room on the tempdb volume",
        FixPreconditionKind.QueryStoreBaseline => $"Query Store baseline of {ObjectFixComposer.BaselineDays.ToString(CultureInfo.InvariantCulture)} days",
        _ => NotSet,
    };

    public static string DisruptionWord(FixDisruption disruption) => disruption switch
    {
        FixDisruption.Online => "online",
        FixDisruption.OnlineEditionLimited => "online (edition-limited)",
        FixDisruption.QuietPeriod => "needs a quiet period",
        FixDisruption.Offline => "offline",
        _ => NotSet,
    };

    public static string RiskWord(FixRisk risk) => risk switch
    {
        FixRisk.Low => "low",
        FixRisk.Medium => "medium",
        FixRisk.High => "high",
        _ => NotSet,
    };

    // ── fix round 1: words that were literals in the probes, the builder, the PDF, the service and the page ──

    public const string NotRead = "not read";
    public const string AnotherFile = "another file";
    public const string Unknown = "unknown";
    public const string NoRow = "no row";
    public const string NoConnection = "no connection";

    public static string NoDatabaseFound(string database) => $"no database named {database} was found";
    public const string EditionUnreadable = "the edition could not be read";
    public const string ValueUnreadable = "the value could not be read (the object, file or group was not found)";
    public const string PercentageNotRead = "the audit did not read the percentage; this is the value now";
    public const string BackupHistoryUnreadable = "msdb backup history could not be read";
    public const string PageVerifyUnreadable = "the databases' PAGE_VERIFY settings could not be read";
    public const string VolumeUnreadable = "the free space on the tempdb volume could not be read (no tempdb file of that name was found)";
    public const string QueryStoreUnreadable = "the Query Store state and history could not be read";
    public static string ExpectedUnreadable(string expected) => $"the expected value '{expected}' has no number to compare with";
    public static string NoProbeFor(FixPreconditionKind kind) => "this SQLTriage version has no probe for " + PreCheckName(kind);
    public static string CouldNotRead(string reason) => "could not read: " + reason;

    // ── lane bundle-change-plan-residuals: section 5's "Value read" in words (W1, W2; approved by Adrian 2026-11-06,
    //    is judged on the raw read (ChangePlanProbes.Judge), never on these words. ──

    /// <summary>W1: the edition read as words, the raw token kept in brackets; any other number stays "EngineEdition N".</summary>
    public static string EditionRead(string raw) => raw switch
    {
        "EngineEdition 3" => "Enterprise, Developer or Evaluation (EngineEdition 3)",
        "EngineEdition 8" => "Azure SQL Managed Instance (EngineEdition 8)",
        "EngineEdition 2" => "Standard or Web (EngineEdition 2)",
        "EngineEdition 4" => "Express (EngineEdition 4)",
        _ => raw,
    };

    /// <summary>W2: a backup that msdb has no record of.</summary>
    public const string NoneRecorded = "none recorded";

    /// <summary>W2: the last full and last log backup times as msdb holds them (server local time); null = none recorded.</summary>
    public static string BackupRead(string? lastFull, string? lastLog) =>
        $"Last full backup {lastFull ?? NoneRecorded}, last log backup {lastLog ?? NoneRecorded} (server time, from msdb)";

    /// <summary>Section 7, column "Value before the change", for a step whose fix has no captured value to show.</summary>
    public const string NotCapturedByAudit = "not captured by the audit";

    // The Reports page card (Pages/ReportBundles.razor). Community compiles the page without this folder, so the page
    // takes these through a profile-fenced block; the card is never rendered there.
    public const string CardTitle = "Change plan";
    public const string CardDescription = "A staged change plan from this server's latest stored audit: each change with its pre-checks, rollback and verification, as a PDF and a .sql script. SQLTriage runs nothing on the server.";
    public const string PickSingleServer = "Pick a single server";
    public const string Generating = "Generating the plan";

    public static string BlockedLine(string reason) => $"{Blocked}: {reason}. This step stays commented out until the folder is known.";

    public static string PreCheckFailedLine(int failed) =>
        $"{failed.ToString(Inv)} pre-change check(s) failed for this step. Resolve them before running it.";

    public static string FolderSource(bool fromMsdb) => fromMsdb
        ? "from the folder of this database's most recent log backup (msdb)"
        : "from SERVERPROPERTY('InstanceDefaultBackupPath')";

    public const string RollbackNotRun = "Rollback (not run by this script):";

    public const string ColObject = "Object";
    public const string ColWhat = "What";
    public const string ColWhy = "Why";
    public const string ColStep = "Step";
    public const string ColCheck = "Check";
    public const string ColExpected = "Expected";
    public const string ColValueRead = "Value read";
    public const string ColTimeRead = "Time read";
    public const string ColResult = "Result";
    public const string ColStatement = "Statement";
    public const string ColCapturedValue = "Value before the change";
    public const string ColVerify = "How to verify";
    public const string ColMeasuredAfter = "Measured after the change";
    public const string ColCheckId = "Check id";
    public const string ColTitle = "Title";
    public const string ColObjects = "Objects";
    public const string ColReason = "Reason";
    public const string ColChange = "Change";
    public const string ColCost = "Cost";
    public const string ColEditionNote = "Edition";

    public static string NotReversible(string reason) => "Not reversible: " + reason;

    /// <summary>A UTC time as the plan prints it.</summary>
    public static string Utc(DateTime t) =>
        DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss", Inv) + " UTC";

    public static string FooterMeta(string server, DateTime generatedUtc) => $"SQLTriage. {Title(server)}. Generated {Utc(generatedUtc)}.";
}
