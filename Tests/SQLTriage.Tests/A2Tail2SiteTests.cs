/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A2 TAIL 2 (brief ruling W2R2): one fact per site the tail changed. Each fact
/// is RED at the base c557eda7 and green after; each has one mutant at its call site (a2/t2/mutations.json).
///
/// <para><b>Two kinds of fact, said plainly.</b> BEHAVIOUR facts drive product code: the capped scheduled-task read
/// through a real store, the shared <c>CappedRows</c> rule, the Pain Now job wording, the restore-verify sentence,
/// the alert template copy-change-save, the index-analysis connection mark, and the return types of the two
/// INV-H2 reads. New members are reached by REFLECTION so this file compiles at the base, where they do not exist.
/// SITE facts read the SOURCE of a named member and look for the call the ruling asks for: that part is a TRIPWIRE
/// on text, not a guarantee, and it exists because the member cannot be driven here (a WPF start block, a Blazor
/// page handler, a read that needs a live SQL Server). The censuses own the set: CappedHistoryReadCensusTests,
/// CancelledReadLoggedAsFailureCensusTests, HistoryReadCensusTests, HistoryReadCallerCensusTests,
/// SessionSafetyCensusTests, TransientHandleReplaceMoveCensusTests.</para>
/// </summary>
public sealed class A2Tail2SiteTests
{
    private static readonly Assembly Product = typeof(HistoryRead).Assembly;

    private static string Root => RawPassedScan.RepoRoot().FullName;

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ");

    /// <summary>The source of every method called <paramref name="method"/> in type <paramref name="type"/> of a .cs
    /// file, white space collapsed. Found through the syntax tree, so a comment elsewhere in the file cannot answer.</summary>
    private static string Method(string relative, string type, string method)
    {
        var root = CSharpSyntaxTree.ParseText(Read(relative)).GetRoot();
        var found = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText == method
                     && m.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == type)
            .Select(m => m.ToString())
            .ToList();
        Assert.True(found.Count > 0, $"{relative}: no method {type}.{method} was found");
        return Flat(string.Join("\n", found));
    }

    /// <summary>A member of a .razor @code block: from its signature to the next member at the same indent.</summary>
    private static string RazorMember(string relative, string signature)
    {
        var text = Read(relative);
        var start = text.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{relative}: '{signature}' was not found");
        var from = start + signature.Length;
        var ends = new[] { "\n    private ", "\n    public ", "\n    protected ", "\n    internal " }
            .Select(marker => text.IndexOf(marker, from, StringComparison.Ordinal))
            .Where(i => i >= 0)
            .ToList();
        var end = ends.Count == 0 ? text.Length : ends.Min();
        return Flat(text.Substring(start, end - start));
    }

    private static Type CappedRowsType()
    {
        var type = Product.GetType("SQLTriage.Data.Services.CappedRows");
        Assert.True(type != null, "SQLTriage.Data.Services.CappedRows is not in the product: a capped history read has nothing to raise its notice with");
        return type!;
    }

    /// <summary><c>CappedRows.NoteOf(rows)</c>, by reflection.</summary>
    private static string? CapNoteOf(object? rows)
    {
        var noteOf = CappedRowsType().GetMethod("NoteOf", BindingFlags.Public | BindingFlags.Static);
        Assert.True(noteOf != null, "CappedRows.NoteOf is missing");
        return (string?)noteOf!.Invoke(null, new[] { rows });
    }

    // ── K5 ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>SITE fact (tripwire on text): the WPF start block cannot be driven in a test.</summary>
    [Fact]
    public void K5_the_start_block_decides_a_cancel_through_the_classifier()
    {
        var app = Flat(Read("App.xaml.cs"));
        Assert.Contains("catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, startToken))", app);
        Assert.Contains("CancellationClassifier.LogCoincident(null, cancelEx);", app);
        Assert.DoesNotContain("catch (OperationCanceledException) when (startToken.IsCancellationRequested)", app);
    }

    // ── K14: capped history reads ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// BEHAVIOUR, through a real store: four stored runs read with a cap of three come back as the newest three and
    /// the list says rows were left out; read with a cap of four (exactly what is stored) there is NO notice, because
    /// nothing was left unread (K14: the notice fires only when rows really were left unread).
    /// </summary>
    [Fact]
    public void K14_a_capped_scheduled_task_read_says_when_rows_were_left_out_and_only_then()
    {
        var dir = Path.Combine(Path.GetTempPath(), "a2t2-taskhist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new ScheduledTaskHistoryService(
            NullLogger<ScheduledTaskHistoryService>.Instance, 90, Path.Combine(dir, "task-history.db"));
        try
        {
            var first = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 4; i++)
                Assert.True(store.InsertExecution(new ScheduledTaskExecution
                {
                    TaskId = "t1",
                    TaskName = "Task " + i,
                    ServerName = "S",
                    Status = "Success",
                    StartedAt = first.AddHours(i),
                }) > 0, "fixture: the run was not stored");

            var cut = store.GetRecentExecutions(3);
            Assert.False(cut.CouldNotRead);
            Assert.Equal(new[] { "Task 3", "Task 2", "Task 1" }, cut.Value.Select(e => e.TaskName).ToArray());
            Assert.Equal("Showing the newest 3 rows. Older rows were not read.", CapNoteOf(cut.Value));

            var byTask = store.GetExecutionsByTask("t1", 2);
            Assert.Equal(new[] { "Task 3", "Task 2" }, byTask.Value.Select(e => e.TaskName).ToArray());
            Assert.Equal("Showing the newest 2 rows. Older rows were not read.", CapNoteOf(byTask.Value));

            var whole = store.GetRecentExecutions(4);
            Assert.Equal(4, whole.Value.Count);
            Assert.Null(CapNoteOf(whole.Value));
        }
        finally
        {
            (store as IDisposable)?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* best effort: the temp folder is the test's own */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }

    /// <summary>BEHAVIOUR of the shared rule on a table (the deadlock read's shape): three rows under a cap of two
    /// become two and the table carries the notice; two rows under a cap of two are left alone with no notice.</summary>
    [Fact]
    public void K14_the_shared_rule_cuts_a_table_past_its_cap_and_says_so()
    {
        var trim = CappedRowsType().GetMethod("TrimToCap", new[] { typeof(DataTable), typeof(int) });
        Assert.True(trim != null, "CappedRows.TrimToCap(DataTable, int) is missing");

        DataTable Table(int rows)
        {
            var t = new DataTable();
            t.Columns.Add("event_time", typeof(string));
            for (var i = 0; i < rows; i++) t.Rows.Add("row " + i);
            return t;
        }

        var cut = Table(3);
        trim!.Invoke(null, new object[] { cut, 2 });
        Assert.Equal(new[] { "row 0", "row 1" }, cut.Rows.Cast<DataRow>().Select(r => (string)r[0]).ToArray());
        Assert.Equal("Showing the newest 2 rows. Older rows were not read.", CapNoteOf(cut));

        var whole = Table(2);
        trim.Invoke(null, new object[] { whole, 2 });
        Assert.Equal(2, whole.Rows.Count);
        Assert.Null(CapNoteOf(whole));

        var onePast = CappedRowsType().GetMethod("OnePast", BindingFlags.Public | BindingFlags.Static);
        Assert.True(onePast != null, "CappedRows.OnePast is missing");
        Assert.Equal(1001, (int)onePast!.Invoke(null, new object[] { 1000 })!);
        Assert.Equal(0, (int)onePast.Invoke(null, new object[] { 0 })!);
        Assert.Equal(int.MaxValue, (int)onePast.Invoke(null, new object[] { int.MaxValue })!);
    }

    /// <summary>SITE facts (tripwire on text): every capped SQLite history read asks for one row past its cap and
    /// trims through the shared rule, and the Alerts page shows the notice.</summary>
    [Theory]
    [InlineData("Data/Services/AlertHistoryService.cs", "AlertHistoryService", "GetActiveAlerts", "CappedRows.OnePast(maxRows)")]
    [InlineData("Data/Services/AlertHistoryService.cs", "AlertHistoryService", "GetRecentHistory", "CappedRows.OnePast(maxRecords)")]
    [InlineData("Data/Services/AlertHistoryService.cs", "AlertHistoryService", "GetHistoryByAlert", "CappedRows.OnePast(maxRecords)")]
    [InlineData("Data/Services/AlertHistoryService.cs", "AlertHistoryService", "QueryRecords", "CappedRows.TrimToCap(records);")]
    [InlineData("Data/Services/ScheduledTaskHistoryService.cs", "ScheduledTaskHistoryService", "GetRecentExecutions", "CappedRows.OnePast(maxRecords)")]
    [InlineData("Data/Services/ScheduledTaskHistoryService.cs", "ScheduledTaskHistoryService", "GetExecutionsByTask", "CappedRows.OnePast(maxRecords)")]
    [InlineData("Data/Services/ScheduledTaskHistoryService.cs", "ScheduledTaskHistoryService", "QueryRecords", "CappedRows.TrimToCap(records);")]
    [InlineData("Data/Services/BlockingHistoryService.cs", "BlockingHistoryService", "ReadEventsInternalAsync", "CappedRows.OnePast(maxRows)")]
    [InlineData("Data/Services/BlockingHistoryService.cs", "BlockingHistoryService", "ReadEventsInternalAsync", "CappedRows.TrimToCap(results);")]
    [InlineData("Data/Services/BlockingHistoryService.cs", "BlockingHistoryService", "GetDeadlocksAsync", "CappedRows.OnePast(maxRows)")]
    [InlineData("Data/Services/BlockingHistoryService.cs", "BlockingHistoryService", "GetDeadlocksAsync", "CappedRows.TrimToCap(table, maxRows);")]
    public void K14_each_capped_store_read_asks_one_row_past_its_cap_and_trims(string file, string type, string method, string call)
    {
        Assert.Contains(call, Method(file, type, method));
    }

    [Fact]
    public void K14_the_alerts_page_shows_the_cap_notice_of_its_history_read()
    {
        Assert.Contains("_historyCapNote = _historyNote == null ? CappedRows.NoteOf(read.Value) : null;",
            RazorMember("Pages/Alerts.razor", "private void LoadHistory()"));
        Assert.Contains("@_historyCapNote", Read("Pages/Alerts.razor"));
    }

    /// <summary>BEHAVIOUR: the failed-job read is TOP (50). A list that reached the cap is worded "at least 50";
    /// below the cap the count is the count.</summary>
    [Fact]
    public void K14_pain_now_words_a_job_list_at_its_cap_as_at_least()
    {
        var jobs = typeof(PainNowAnalyzer).GetMethod("Jobs", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.True(jobs != null, "fixture: PainNowAnalyzer.Jobs was not found");

        List<JobFailureRow> Failures(int n) => Enumerable.Range(0, n)
            .Select(i => new JobFailureRow("job " + i, new DateTime(2026, 11, 1, 0, 0, 0).AddSeconds(i), "failed"))
            .ToList();

        var atCap = jobs!.Invoke(null, new object[] { Failures(50) })!.ToString()!;
        Assert.Contains("At least 50 Agent job runs failed", atCap);
        Assert.Contains("at least 50 failed", atCap);

        var below = jobs.Invoke(null, new object[] { Failures(49) })!.ToString()!;
        Assert.Contains("49 Agent job runs failed", below);
        Assert.DoesNotContain("least", below, StringComparison.OrdinalIgnoreCase);

        // The number the wording compares with is the number the SQL carries.
        var cap = typeof(PainNowSampler).GetField("JobFailureCap", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.True(cap != null, "PainNowSampler.JobFailureCap is missing");
        Assert.Contains("SELECT TOP (" + (int)cap!.GetRawConstantValue()! + ") j.name", PainNowSampler.Batch);
    }

    // ── K7b and INV-H2 ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>SITE facts (tripwire on text): the two callers read the flag before the value. No behaviour changes:
    /// a could-not-read fell back to the same answer before; the census is HistoryReadCallerCensusTests.</summary>
    [Fact]
    public void K7b_check_execution_reads_the_flag_before_the_value()
    {
        Assert.Contains("if (latestRead.CouldNotRead) return PassRateScore(results);",
            Method("Data/CheckExecutionService.cs", "CheckExecutionService", "ResolveComposite"));
        Assert.Contains("if (!fromHistoryRead.CouldNotRead)", Flat(Read("Data/CheckExecutionService.cs")));
    }

    /// <summary>BEHAVIOUR of the contract: the three store reads return HistoryRead (INV-H2), so a failed read can
    /// no longer come back as an empty list. The pages that show them are checked beside it (tripwire on text).</summary>
    [Fact]
    public void INV_H2_the_benchmark_and_cache_metric_reads_return_HistoryRead_and_their_pages_show_it()
    {
        static bool IsHistoryRead(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(HistoryRead<>);

        var runs = typeof(BenchmarkService).GetMethod("GetLatestRuns")!.ReturnType;
        Assert.True(IsHistoryRead(runs), "BenchmarkService.GetLatestRuns returns " + runs);

        foreach (var name in new[] { "GetHourlyMetricsAsync", "GetDailyMetricsAsync" })
        {
            var returned = typeof(CacheMetricsService).GetMethod(name)!.ReturnType;
            Assert.True(returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Task<>)
                        && IsHistoryRead(returned.GetGenericArguments()[0]),
                "CacheMetricsService." + name + " returns " + returned);
        }

        var benchmark = Read("Pages/Benchmark.razor");
        Assert.Contains("_runsNote = runsRead.NoteText;", benchmark);
        Assert.Contains("if (runsRead.CouldNotRead) return;", benchmark);
        Assert.Contains("@_runsNote", benchmark);

        var refresh = Method("Pages/Settings.razor.cs", "Settings", "RefreshCacheMetrics");
        Assert.Contains("var hourlyNote = hourlyRead.NoteText;", refresh);
        Assert.Contains("var dailyNote = dailyRead.NoteText;", refresh);
        Assert.Contains("_cacheMetricsNote = hourlyNote ?? dailyNote;", refresh);
        Assert.Contains("@_cacheMetricsNote", Read("Pages/Settings.razor"));
    }

    // ── K8 ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>SITE fact (tripwire on text; the read needs a live server): a -2 before the connection opened is a
    /// connect timeout and is worded as not reached; only one after the open is the read's own time limit.</summary>
    [Fact]
    public void K8_the_plan_cache_read_words_a_connect_timeout_as_not_reached()
    {
        var read = Method("Data/Services/PlanProbe/PlanCacheReader.cs", "PlanCacheReader", "ReadAsync");
        Assert.Contains("await conn.OpenAsync(ct).ConfigureAwait(false); connectionOpened = true;", read);
        Assert.Contains("return connectionOpened ? PlanCacheSnapshot.Skip(TimeoutSentence, PlanProbeSkipKind.Timeout) "
                        + ": PlanCacheSnapshot.Skip(ConnectTimeoutSentence, PlanProbeSkipKind.NotReachable);", read);

        var sentence = typeof(SQLTriage.Data.Services.PlanProbe.PlanCacheReader)
            .GetField("ConnectTimeoutSentence", BindingFlags.Public | BindingFlags.Static);
        Assert.True(sentence != null, "PlanCacheReader.ConnectTimeoutSentence is missing");
        var text = (string)sentence!.GetRawConstantValue()!;
        Assert.Contains("could not be reached in time", text);
        Assert.DoesNotContain("timed out at its limit", text);
    }

    /// <summary>BEHAVIOUR: only the number -2 reaches the classifier, and -2 is a connect timeout as well as a
    /// command timeout, so the sentence must be true for both. It no longer says the verification ran.</summary>
    [Fact]
    public void K8_the_restore_verify_timeout_sentence_is_true_for_a_connect_timeout_too()
    {
        var classified = RestoreVerifyService.Classify(new List<int> { -2 });
        Assert.Equal(RestoreVerifyOutcome.CouldNotRun, classified.Outcome);
        Assert.DoesNotContain("the verification timed out against the task's command timeout", classified.Reason);
        Assert.Contains("the server did not answer in time (SQL error -2)", classified.Reason);
        Assert.Contains("the connection attempt or the verification ran past its time limit", classified.Reason);
    }

    /// <summary>BEHAVIOUR of the mark, and the two call sites (tripwire on text): what the usage-window read lets out
    /// left an OPEN connection, so the page words it as the query's failure, not the connect's.</summary>
    [Fact]
    public void K8_index_analysis_marks_what_leaves_an_open_connection_and_the_page_asks()
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var mark = typeof(IndexAnalysisService).GetMethod("MarkConnectionOpened", Any);
        var asked = typeof(IndexAnalysisService).GetMethod("ConnectionHadOpened", Any);
        Assert.True(mark != null && asked != null, "IndexAnalysisService.MarkConnectionOpened / ConnectionHadOpened are missing");

        var inner = new InvalidOperationException("inner");
        Assert.False((bool)asked!.Invoke(null, new object?[] { inner })!);
        Assert.False((bool)asked.Invoke(null, new object?[] { null })!);
        mark!.Invoke(null, new object[] { inner });
        Assert.True((bool)asked.Invoke(null, new object?[] { inner })!);
        Assert.True((bool)asked.Invoke(null, new object?[] { new Exception("outer", inner) })!);

        Assert.Contains("MarkConnectionOpened(cancelEx); throw;",
            Method("Data/Services/IndexAnalysisService.cs", "IndexAnalysisService", "ReadUsageWindowAsync"));
        Assert.Contains("IndexAnalysisService.ConnectionHadOpened(ex) ? FixContext.OwnLimitQuery : FixContext.CheckRun",
            Flat(Read("Pages/IndexAnalysis.razor")));
    }

    // ── K10 ───────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>SITE facts (tripwire on text; both reads need a live server). The census is SessionSafetyCensusTests.</summary>
    [Fact]
    public void K10_the_replica_read_is_prefixed_and_the_mail_chain_applies_session_safety_once_per_rental()
    {
        Assert.Contains("cmd.CommandText = SqlSessionSafety.DefaultPrefix + @\"",
            Method("Data/Services/LicensingEstimator.cs", "LicensingEstimator", "ProbeAgReplicasAsync"));

        const string file = "Data/Services/AgentMailChainProbe.cs";
        const string apply = "await conn.OpenAsync(ct); // K10 (W5-10): session safety ONCE per rental, straight after the open; "
                           + "every read below runs under it. if (conn is SqlConnection sqlConn) "
                           + "await SqlSessionSafety.ApplyAsync(sqlConn, cancellationToken: ct);";
        Assert.Contains(apply, Method(file, "AgentMailChainProbe", "ReadOperatorsWithAsync"));
        Assert.Contains(apply, Method(file, "AgentMailChainProbe", "ReadMailChainWithAsync"));
        Assert.DoesNotContain("ApplyAsync(", Method(file, "AgentMailChainProbe", "ReadOrRecordGapAsync"));
    }

    // ── K12 ───────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>SITE facts (tripwire on text): the three overwriting copies go through the shared mover, whose retry
    /// behaviour has its own tests. The census is TransientHandleReplaceMoveCensusTests.</summary>
    [Theory]
    [InlineData("Data/DashboardConfigService.cs", "DashboardConfigService", "Save", "AtomicFileMover.CopyOverTarget(_configPath, _backupPath);")]
    [InlineData("Data/DashboardFactoryReset.cs", "DashboardFactoryReset", "ResetDashboard", "try { AtomicFileMover.CopyOverTarget(configPath, backupPath); }")]
    public void K12_an_overwriting_copy_goes_through_the_shared_mover(string file, string type, string method, string call)
    {
        var body = Method(file, type, method);
        Assert.Contains(call, body);
        Assert.DoesNotContain("File.Copy(", body);
    }

    [Fact]
    public void K12_the_seeder_refresh_goes_through_the_shared_mover()
    {
        var seeder = Flat(Read("Data/Services/ConfigDefaultsSeeder.cs"));
        Assert.Contains("AtomicFileMover.CopyOverTarget(src, dst);", seeder);
        Assert.DoesNotContain("File.Copy(src, dst, overwrite: true);", seeder);
    }

    /// <summary>
    /// BEHAVIOUR (W6-08): the template copy is made, changed and saved inside the service, from the config in force.
    /// One channel is changed; the others are the very objects that were in force; the file on disk has the change.
    /// </summary>
    [Fact]
    public void W6_08_a_template_change_is_copied_changed_and_saved_inside_the_service()
    {
        var dir = Path.Combine(Path.GetTempPath(), "a2t2-templates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "alert-templates.json");
            var service = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, path);
            var before = service.Config;
            var teamsBefore = before.Teams;

            var change = typeof(AlertTemplateService).GetMethod("Change", new[] { typeof(Action<AlertTemplateConfig>) });
            Assert.True(change != null, "AlertTemplateService.Change(Action<AlertTemplateConfig>) is missing: the page still builds its copy outside the service lock");

            var edited = new ChannelTemplate { Subject = "tail 2 subject", Body = "body", Description = "d" };
            Action<AlertTemplateConfig> set = copy => copy.Email = edited;
            Assert.True((bool)change!.Invoke(service, new object[] { set })!);

            Assert.NotSame(before, service.Config);
            Assert.Same(edited, service.Config.Email);
            Assert.Same(teamsBefore, service.Config.Teams);
            Assert.Equal(before.Version, service.Config.Version);

            var reloaded = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, path);
            Assert.Equal("tail 2 subject", reloaded.Config.Email.Subject);
            Assert.Equal(teamsBefore.Subject, reloaded.Config.Teams.Subject);

            var save = RazorMember("Pages/Alerts.razor", "private void SaveTemplate()");
            Assert.Contains("Templates.Change(updated =>", save);
            Assert.DoesNotContain("Templates.Update(", save);
            Assert.DoesNotContain("Templates.Config", save);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* best effort: the temp folder is the test's own */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }

    // ── Settings, Onboarding ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>SITE facts (tripwire on text; page handlers). R3: the browser sends an invariant number. W2R2: a
    /// save that wrote nothing is not called "saved".</summary>
    [Fact]
    public void Settings_parses_the_opex_invariantly_and_does_not_say_saved_when_nothing_was_written()
    {
        var opex = Method("Pages/Settings.razor.cs", "Settings", "OnMonthlyOpexChanged");
        Assert.Contains("System.Globalization.CultureInfo.InvariantCulture, out var opex)", opex);

        var azure = Method("Pages/Settings.razor.cs", "Settings", "SaveAzureConfig");
        Assert.Contains("var nothingWritten = azureSaved == StoreWriteOutcome.NothingToWrite;", azure);
        Assert.Contains("_azureSuccess = !nothingWritten;", azure);
        Assert.Contains("_azureResult = nothingWritten ? NoSettingsFileToUpdateText : \"Azure Blob configuration saved (credentials encrypted).\";", azure);
        Assert.Contains("internal const string NoSettingsFileToUpdateText = \"There was no settings file to update.\";",
            Flat(Read("Pages/Settings.razor.cs")));
    }

    /// <summary>SITE fact (tripwire on text): the previous run's source is disposed when it is replaced.</summary>
    [Fact]
    public void Onboarding_disposes_the_previous_cancellation_source_when_it_replaces_it()
    {
        Assert.Contains("_cts?.Dispose(); _cts = new CancellationTokenSource();",
            RazorMember("Pages/Onboarding.razor", "private async Task RunQuickCheckAsync(ServerConnection conn)"));
    }
}
