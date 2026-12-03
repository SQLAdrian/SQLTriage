/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using System.Text.Json;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, fix round A3-5, row A3-5-X1: the write path of
/// <see cref="AlertDefinitionService"/> across PROCESSES. Two service instances over one temp file stand in for the
/// desktop and the Windows service (the two-host shape of <see cref="GlobalDefaultsReloadTests"/>).
///
/// <para><b>INVARIANT (X).</b> A write of alert-definitions.json starts from the file's content whenever the
/// file's last-write stamp differs from the stamp this process recorded for its alerts. LIMITS (stated at
/// AlertDefinitionService.ReloadAlertsIfTheFileChanged): there is no cross-process lock, so two processes that save
/// inside the same few milliseconds still race and the last writer wins; and a change that leaves the stamp equal is
/// not seen.</para>
///
/// <para><b>What was wrong at 19923032.</b> Each process read the alerts list once, in its constructor. The engine
/// tick re-read <c>globalDefaults</c> alone. So a save in one process wrote its in-memory alerts over the other
/// process's newer edits: a lost update under a green "saved".</para>
///
/// <para>One fact per shape row of the brief. After the other process's save every fact calls
/// <see cref="U3DefinitionsFiles.BumpStamp"/>: two saves inside one clock tick can carry one stamp, and the fact
/// would then pass or fail by timing. Each fact says whether it is RED at 19923032 by assertion or a REGRESSION
/// GUARD the base passes. The last fact reads the IL (STRUCTURE): every method of the service that calls Save calls
/// the write-path check first. Not run by the builder (no dotnet): read, not run.</para>
/// </summary>
public sealed class A3FixAlertCrossHostTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a35-cross-host-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    private const string Check = "ReloadAlertsIfTheFileChanged";
    private const string AlertGoneToast = "Nothing was saved. The alert is no longer in the definitions file. Reload the page.";

    public A3FixAlertCrossHostTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "alert-definitions.json");
        U3DefinitionsFiles.Write(_path, Globals(), Alert("x"), Alert("y"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best effort: the temp folder is the test's own */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    // ── the fixture ───────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Reminder 6 and retention 456: values this product never shipped, so the settings migrator that runs in
    /// the service's constructor leaves the file alone.</summary>
    private static AlertGlobalDefaults Globals() => new() { CooldownMinutes = 6, RetentionDays = 456 };

    private static AlertDefinition Alert(string id) => new()
    {
        Id = id, Name = id, Severity = "Medium", Description = "as first written", Thresholds = new AlertThresholds { Warning = 1 },
    };

    private AlertDefinitionService Service(U3CapturingLogger<AlertDefinitionService>? log = null) => U3DefinitionsFiles.Service(_path, log);

    private AlertDefinitionsFile FileNow() =>
        JsonSerializer.Deserialize<AlertDefinitionsFile>(File.ReadAllText(_path), AlertDefinitionService.JsonOptions)!;

    private AlertDefinition? FileAlert(string id) => FileNow().Alerts.FirstOrDefault(a => a.Id == id);

    private string FileIds() => string.Join(",", FileNow().Alerts.Select(a => a.Id));

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, AlertDefinitionService.JsonOptions);

    /// <summary>The OTHER process saves, and the file's stamp is then made to differ from the one it had (the TEST STEP
    /// of ruling A35C-8).</summary>
    private void TheOtherProcessSaves(Func<StoreWriteOutcome> save)
    {
        var before = File.GetLastWriteTimeUtc(_path);
        var outcome = save();
        Assert.True(outcome == StoreWriteOutcome.Saved, $"fixture: the other process's save did not land ({outcome})");
        U3DefinitionsFiles.BumpStamp(_path, before);
    }

    /// <summary>The file is written by something that is not this process (an editor, the other host's start), and its
    /// stamp is made to differ.</summary>
    private void TheFileIsWrittenFromOutside(Action write)
    {
        var before = File.GetLastWriteTimeUtc(_path);
        write();
        U3DefinitionsFiles.BumpStamp(_path, before);
    }

    private static readonly string[] WriterNames = { "UpdateAlertField", "UpdateAlert", "UpdateGlobalDefaultsField", "UpdateGlobalDefaults" };

    /// <summary>One save through each of the FOUR methods that call Save. 0 and 1 save alert y (one field; the whole
    /// definition); 2 and 3 save a global setting (one field; the whole settings object, the internal writer).</summary>
    private static StoreWriteOutcome Save(AlertDefinitionService service, int writer)
    {
        switch (writer)
        {
            case 0: return service.UpdateAlertField("y", a => a.Severity = "Critical");
            case 1:
                var whole = Alert("y");
                whole.Severity = "Critical";
                return service.UpdateAlert(whole);
            case 2: return service.UpdateGlobalDefaultsField(d => d.RetentionDays = 600);
            case 3: return service.UpdateGlobalDefaults(new AlertGlobalDefaults { CooldownMinutes = 6, RetentionDays = 600 });
            default: throw new ArgumentOutOfRangeException(nameof(writer));
        }
    }

    /// <summary>Whether the save of <see cref="Save"/> is in the FILE.</summary>
    private bool SaveIsInTheFile(int writer) =>
        writer < 2 ? FileAlert("y")?.Severity == "Critical" : FileNow().GlobalDefaults.RetentionDays == 600;

    // ── shape rows: the other process saved; this process saves ───────────────────────────────────────────────

    /// <summary>
    /// Shape rows "another process saved alert X's threshold; this process saves alert Y's severity" (UpdateAlertField),
    /// "... this process saves a global setting" (UpdateGlobalDefaultsField), and the same through the two whole-object
    /// writers (UpdateAlert of ANOTHER alert, and the internal UpdateGlobalDefaults). Required: the save lands and the
    /// file holds BOTH edits; this process holds the other's edit too. RED at 19923032 by assertion, all four rows:
    /// this process wrote its old alerts list over the other's threshold.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Another_processes_alert_edit_survives_this_processes_save(int writer)
    {
        var other = Service();
        var mine = Service();
        TheOtherProcessSaves(() => other.UpdateAlertField("x", a => a.Thresholds.Warning = 77));

        var outcome = Save(mine, writer);

        Assert.True(outcome == StoreWriteOutcome.Saved, $"A3-5-X1 ({WriterNames[writer]}): the save did not land ({outcome})");
        Assert.True(FileAlert("x")?.Thresholds.Warning == 77,
            $"A3-5-X1 (lost update, {WriterNames[writer]}): another process saved alert x's warning threshold (77), and this process's "
            + $"save wrote its old alerts over it. The file holds {FileAlert("x")?.Thresholds.Warning}. A save must start from the "
            + "file's content when the file changed after this process read its alerts.");
        Assert.True(SaveIsInTheFile(writer), $"A3-5-X1 ({WriterNames[writer]}): this process's own edit is not in the file");
        Assert.True(mine.GetAlert("x")?.Thresholds.Warning == 77,
            $"A3-5-X1 ({WriterNames[writer]}): after the save this process still holds its old alert x, not the one the file holds");
    }

    /// <summary>
    /// Shape row "another process saved X; this process Full-Edits X (UpdateAlert)": this process's WHOLE definition
    /// of x wins (the Full Edit form is the last writer, as ruled), and every OTHER alert keeps the file's content.
    /// RED at 19923032 by assertion: the other process's edit of alert y was lost.
    /// </summary>
    [Fact]
    public void A_full_edit_of_one_alert_wins_whole_and_every_other_alert_keeps_the_files_content()
    {
        var other = Service();
        var mine = Service();
        TheOtherProcessSaves(() => other.UpdateAlertField("x", a => { a.Thresholds.Warning = 77; a.Description = "the other process's description"; }));
        TheOtherProcessSaves(() => other.UpdateAlertField("y", a => a.Thresholds.Warning = 88));

        var whole = Alert("x");
        whole.Description = "this process's whole definition";
        whole.Thresholds.Warning = 5;
        var outcome = mine.UpdateAlert(whole);

        Assert.True(outcome == StoreWriteOutcome.Saved, $"A3-5-X1 (UpdateAlert): the Full Edit did not land ({outcome})");
        var x = FileAlert("x");
        Assert.True(x != null && x.Description == "this process's whole definition" && x.Thresholds.Warning == 5,
            $"A3-5-X1 (UpdateAlert): the Full Edit's whole definition of x is not what the file holds (description \"{x?.Description}\", warning {x?.Thresholds.Warning})");
        Assert.True(FileAlert("y")?.Thresholds.Warning == 88,
            "A3-5-X1 (lost update, UpdateAlert): a Full Edit of alert x wrote this process's old alert y over the threshold another "
            + $"process saved (88). The file holds {FileAlert("y")?.Thresholds.Warning}.");
    }

    /// <summary>
    /// Shape row "another process saved X; this process's tick ran RefreshGlobalDefaultsIfChanged; then this process
    /// saves Y". The tick re-reads the global settings ALONE, so afterwards this process's alerts are still the old
    /// ones; the save must still see that and read the file. Required: the file holds both edits. RED at 19923032 by
    /// assertion. Mutant a35__refresh-advances-the-alerts-stamp turns it red.
    /// </summary>
    [Fact]
    public void A_save_after_the_ticks_global_refresh_still_starts_from_the_file()
    {
        var other = Service();
        var mine = Service();
        TheOtherProcessSaves(() => other.UpdateAlertField("x", a => a.Thresholds.Warning = 77));

        mine.RefreshGlobalDefaultsIfChanged();   // the engine tick: globalDefaults alone, the alerts are not read
        Assert.True(mine.GetAlert("x")?.Thresholds.Warning == 1, "fixture: the tick's refresh reloaded the alerts list, so this is not the shape");

        var outcome = mine.UpdateAlertField("y", a => a.Severity = "Critical");

        Assert.True(outcome == StoreWriteOutcome.Saved, $"A3-5-X1: the save after the refresh did not land ({outcome})");
        Assert.True(FileAlert("x")?.Thresholds.Warning == 77 && FileAlert("y")?.Severity == "Critical",
            "A3-5-X1 (lost update): after the tick re-read the global settings, a save wrote this process's old alerts over the "
            + $"threshold another process saved. The file holds x warning {FileAlert("x")?.Thresholds.Warning}, y severity {FileAlert("y")?.Severity}. "
            + "RefreshGlobalDefaultsIfChanged must never advance the stamp kept for the alerts.");
    }

    // ── shape rows: the file changed and cannot be used ───────────────────────────────────────────────────────

    /// <summary>
    /// Shape row "the file changed and is EMPTY or UNREADABLE (bad JSON, white space, locked)", all four writers:
    /// REFUSED (RefusedStoreUnreadable); nothing changed in memory or on disk; no .rejected- copy; one Warning; the
    /// alerts stamp is not advanced, so the next save tries again and lands once the file loads. RED at 19923032 by
    /// assertion: the base wrote its memory over the file (Saved), or tried to (WriteFailed on the locked file).
    /// Mutant a35__refused-save-writes-anyway turns it red.
    /// </summary>
    [Theory]
    [InlineData("garbage")]
    [InlineData("empty")]
    [InlineData("locked")]
    public void A_changed_file_that_does_not_load_refuses_every_save_and_changes_nothing(string shape)
    {
        var log = new U3CapturingLogger<AlertDefinitionService>();
        var mine = Service(log);
        var alertsBefore = Json(mine.GetAllAlerts());
        var globalsBefore = Json(mine.GetGlobalDefaults());

        TheFileIsWrittenFromOutside(() =>
        {
            switch (shape)
            {
                case "garbage": File.WriteAllText(_path, "{ this is not json"); break;
                case "empty": File.WriteAllText(_path, "   "); break;
                default: U3DefinitionsFiles.Write(_path, Globals(), Alert("z")); break;   // a good file, held below
            }
        });
        var fileBefore = File.ReadAllBytes(_path);

        var outcomes = new List<StoreWriteOutcome>();
        var held = shape == "locked" ? new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        try
        {
            for (var writer = 0; writer < WriterNames.Length; writer++) outcomes.Add(Save(mine, writer));
        }
        finally { held?.Dispose(); }

        for (var writer = 0; writer < WriterNames.Length; writer++)
            Assert.True(outcomes[writer] == StoreWriteOutcome.RefusedStoreUnreadable,
                $"A3-5-X1 ({shape}, {WriterNames[writer]}): the file changed after this process read it and does not load, and the save "
                + $"answered {outcomes[writer]}. It must be refused (RefusedStoreUnreadable): nothing is written over a file this process cannot read.");
        Assert.True(Json(mine.GetAllAlerts()) == alertsBefore && Json(mine.GetGlobalDefaults()) == globalsBefore,
            $"A3-5-X1 ({shape}): a refused save changed what the service holds");
        Assert.False(mine.IsStoreDamaged, $"A3-5-X1 ({shape}): a refused save marked the store damaged; the load outcome must stay as it was");
        Assert.True(File.ReadAllBytes(_path).SequenceEqual(fileBefore), $"A3-5-X1 ({shape}): a refused save changed the file");
        Assert.True(Directory.GetFiles(_dir, "*.rejected-*").Length == 0, $"A3-5-X1 ({shape}): a refused save took a .rejected- copy");
        var warnings = log.At(LogLevel.Warning).Where(l => l.Contains("Could not re-read", StringComparison.Ordinal)).ToList();
        Assert.True(warnings.Count == 1,
            $"A3-5-X1 ({shape}): four refused saves must log ONE Warning (one per distinct failure per hour); logged {warnings.Count}: {string.Join(" | ", warnings)}");

        // The stamp was not advanced: the next save reads the file again, and lands once the file loads.
        if (shape != "locked")
            TheFileIsWrittenFromOutside(() => U3DefinitionsFiles.Write(_path, Globals(), Alert("z")));
        var after = mine.UpdateAlertField("z", a => a.Severity = "Critical");
        Assert.True(after == StoreWriteOutcome.Saved && FileAlert("z")?.Severity == "Critical" && FileIds() == "z",
            $"A3-5-X1 ({shape}): once the file loads again the next save must start from it and land; it answered {after} and the file holds [{FileIds()}]");
    }

    /// <summary>
    /// Shape row "the file is GONE (deleted after load)", all four writers: NOT refused, because nothing newer exists
    /// to lose. The save writes from memory and the file is there again. REGRESSION GUARD: the base 19923032 passes
    /// it (read as "does not load", the row would refuse every save until restart).
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_file_that_is_gone_is_written_again_from_memory(int writer)
    {
        var mine = Service();
        File.Delete(_path);

        var outcome = Save(mine, writer);

        Assert.True(outcome == StoreWriteOutcome.Saved, $"A3-5-X1 (file gone, {WriterNames[writer]}): the save answered {outcome}; a file that is gone is not a refusal");
        Assert.True(File.Exists(_path) && FileIds() == "x,y" && SaveIsInTheFile(writer),
            $"A3-5-X1 (file gone, {WriterNames[writer]}): the file was not written again from memory with the edit");
    }

    /// <summary>
    /// Shape row "the file did not change": no re-read (one stamp read), behaviour as before. Shown through the
    /// stated limit: new content under the SAME stamp is not seen, so the save writes this process's alerts (the
    /// shape GlobalDefaultsReloadTests.WithTheStampUnchanged_noReadHappens pins for the tick). REGRESSION GUARD: the
    /// base 19923032 passes it.
    /// </summary>
    [Fact]
    public void With_the_stamp_unchanged_the_save_reads_nothing_and_writes_from_memory()
    {
        var mine = Service();
        var stamp = File.GetLastWriteTimeUtc(_path);
        U3DefinitionsFiles.Write(_path, Globals(), Alert("only-in-the-file"));
        File.SetLastWriteTimeUtc(_path, stamp);

        var outcome = mine.UpdateAlertField("y", a => a.Severity = "Critical");

        Assert.True(outcome == StoreWriteOutcome.Saved, $"the save did not land ({outcome})");
        Assert.True(FileIds() == "x,y" && FileAlert("y")?.Severity == "Critical",
            $"A3-5-X1 (stamp unchanged): the save read the file though its stamp had not moved; the file holds [{FileIds()}]");
    }

    // ── shape rows: this process loaded the file DAMAGED ──────────────────────────────────────────────────────

    /// <summary>
    /// Shape row "loaded DAMAGED and the file has NOT changed": as before, the save replaces the file and announces
    /// it (ConfigStoreWriteGuardTests.DamagedAlertDefinitionStore_StillAcceptsTheWrite_AndQuarantinesWhatItCan is the
    /// first pin of this). REGRESSION GUARD: the base 19923032 passes it.
    /// </summary>
    [Fact]
    public void A_file_that_loaded_damaged_and_has_not_changed_is_replaced_and_said()
    {
        File.WriteAllText(_path, "{ this is not json");
        var log = new U3CapturingLogger<AlertDefinitionService>();
        var mine = Service(log);
        Assert.True(mine.IsStoreDamaged, "fixture: the unparsable file loaded");

        var outcome = mine.UpdateGlobalDefaults(new AlertGlobalDefaults { CooldownMinutes = 11 });

        Assert.True(outcome == StoreWriteOutcome.Saved && !mine.IsStoreDamaged && FileNow().GlobalDefaults.CooldownMinutes == 11,
            $"A3-5-X1 (damaged, unchanged): the save must replace the file as before; it answered {outcome}");
        Assert.True(log.All().Any(l => l.Contains("has now been REPLACED", StringComparison.Ordinal)),
            "A3-5-X1 (damaged, unchanged): the save replaced a file that did not load and did not say so");
    }

    /// <summary>
    /// Shape row "loaded DAMAGED, the file has changed and now loads" (the other host repaired it): the save reads
    /// the file again, holds its alerts, is no longer damaged, applies the edit, and does NOT log "has now been
    /// REPLACED" (nothing damaged was replaced). RED at 19923032 by assertion: the base held no alert, so the save
    /// answered NothingToWrite.
    /// </summary>
    [Fact]
    public void A_file_that_loaded_damaged_and_was_repaired_is_read_again_before_the_save()
    {
        File.WriteAllText(_path, "{ this is not json");
        var log = new U3CapturingLogger<AlertDefinitionService>();
        var mine = Service(log);
        Assert.True(mine.IsStoreDamaged, "fixture: the unparsable file loaded");

        TheFileIsWrittenFromOutside(() => U3DefinitionsFiles.Write(_path, Globals(), Alert("x"), Alert("y")));
        var outcome = mine.UpdateAlertField("y", a => a.Severity = "Critical");

        Assert.True(outcome == StoreWriteOutcome.Saved,
            $"A3-5-X1 (damaged, repaired): the file was repaired after this process read it damaged, and the save answered {outcome}. "
            + "It must read the repaired file first and then apply the edit.");
        Assert.False(mine.IsStoreDamaged, "A3-5-X1 (damaged, repaired): after reading the repaired file the store still says it is damaged");
        Assert.True(FileIds() == "x,y" && FileAlert("y")?.Severity == "Critical" && mine.GetAllAlerts().Count == 2,
            $"A3-5-X1 (damaged, repaired): the file does not hold the repaired alerts plus the edit; it holds [{FileIds()}]");
        Assert.False(log.All().Any(l => l.Contains("has now been REPLACED", StringComparison.Ordinal)),
            "A3-5-X1 (damaged, repaired): the save said a damaged file 'has now been REPLACED', and nothing damaged was replaced");
    }

    // ── shape rows: the re-read loaded, then ... ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Shape row "the re-read loaded, then THIS save fails": the outcome is WriteFailed, this process holds the
    /// file's content (the other process's edit) WITHOUT its own edit, and the file is unchanged. RED at 19923032 by
    /// assertion: after the failed save the base still held its old alert x.
    /// </summary>
    [Fact]
    public void A_save_that_fails_after_the_re_read_leaves_the_files_content_in_memory_without_the_edit()
    {
        var other = Service();
        var mine = Service();
        TheOtherProcessSaves(() => other.UpdateAlertField("x", a => a.Thresholds.Warning = 77));
        var fileBefore = File.ReadAllBytes(_path);

        Directory.CreateDirectory(_path + ".tmp");   // the next save fails, the way ConfigStoreWriteGuardTests makes it fail
        var outcome = mine.UpdateAlertField("y", a => a.Severity = "Critical");
        Directory.Delete(_path + ".tmp");

        Assert.True(outcome == StoreWriteOutcome.WriteFailed, $"fixture: the save was to fail, and it answered {outcome}");
        Assert.True(mine.GetAlert("x")?.Thresholds.Warning == 77,
            "A3-5-X1 (re-read, then a failed save): this process does not hold the alert x the file holds (warning 77); it holds "
            + $"{mine.GetAlert("x")?.Thresholds.Warning}");
        Assert.True(mine.GetAlert("y")?.Severity == "Medium", "A3-5-X1: a save that did not land left its edit in the running service");
        Assert.True(File.ReadAllBytes(_path).SequenceEqual(fileBefore), "A3-5-X1: a save that did not land changed the file");
    }

    /// <summary>
    /// Shape row "the re-read no longer holds the alert being saved" (UpdateAlertField and UpdateAlert): NothingToWrite,
    /// nothing written, this process holds the file's alerts, and the subscribers are told once (what the service
    /// holds changed). This is how NothingToWrite is reached in the product: another process saved the file without
    /// the alert. The page then says ONLY "Nothing was saved. The alert is no longer in the definitions file. Reload
    /// the page." (ruling A3R4-MUT-2), whatever could-not-save sentence its handler passed. RED at 19923032 by
    /// assertion: the base still held alert y and wrote it back (Saved).
    /// </summary>
    [Fact]
    public void An_alert_another_process_removed_is_gone_and_nothing_is_written()
    {
        var mine = Service();
        var changed = 0;
        mine.OnDefinitionsChanged += () => changed++;
        TheFileIsWrittenFromOutside(() => U3DefinitionsFiles.Write(_path, Globals(), Alert("x")));   // the other process's file, without alert y
        var fileBefore = File.ReadAllBytes(_path);

        var field = mine.UpdateAlertField("y", a => a.Severity = "Critical");
        var whole = mine.UpdateAlert(Alert("y"));

        Assert.True(field == StoreWriteOutcome.NothingToWrite && whole == StoreWriteOutcome.NothingToWrite,
            "A3-5-X1 (gone): another process saved the file without alert y, and this process's save of y answered "
            + $"UpdateAlertField {field}, UpdateAlert {whole}. Both must answer NothingToWrite: the alert is gone, and it is not written back.");
        Assert.True(File.ReadAllBytes(_path).SequenceEqual(fileBefore), "A3-5-X1 (gone): a save of an alert that is gone changed the file");
        Assert.True(mine.GetAlert("y") == null && string.Join(",", mine.GetAllAlerts().Select(a => a.Id)) == "x",
            "A3-5-X1 (gone): after the save this process does not hold the alerts the file holds");
        Assert.True(changed == 1,
            $"A3-5-X1 (gone): the re-read changed what the service holds, so its subscribers are told once; told {changed} time(s)");

        var page = typeof(AlertDefinitionService).Assembly.GetType("SQLTriage.Pages.Alerts");
        if (page == null)
        {
            // Round A3-6 (ruling A36C-3): absent is accepted ONLY when THE ONE RULE proves the community build removes it.
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Pages.Alerts", _out),
                "SQLTriage.Pages.Alerts is missing from the product assembly, and the community build is not what removes it: the wording is not checked");
            return;
        }
        var wording = page.GetMethod("AlertSaveFailureText", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(wording != null, "A3R4-MUT-2: Pages/Alerts.razor has no AlertSaveFailureText");
        var said = (string)wording!.Invoke(null, new object[]
        {
            "Nothing was saved. The alert definitions file could not be written (disk full, file locked, or permissions denied).", field,
        })!;
        Assert.True(said == AlertGoneToast,
            $"A3R4-MUT-2: for an alert that is gone the page must say ONLY \"{AlertGoneToast}\" (no write was tried, so no disk-full clause); it says \"{said}\"");
    }

    // ── the guard, from the IL ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// STRUCTURE, read from the IL through <see cref="U3IlGraph"/> (as SettingsSaveOutcomeCensusTests reads it): every
    /// method of <see cref="AlertDefinitionService"/> whose body calls Save also calls ReloadAlertsIfTheFileChanged,
    /// at a LOWER offset. So a fifth writer added later cannot save without the check. Liveness: the four writers
    /// are found. RED at 19923032 by assertion: no method there calls the check. It compares call offsets inside one
    /// method body, so it asks which build configuration produced the assembly first (the shared guard).
    /// </summary>
    [Fact]
    public void Every_writer_that_saves_checks_the_file_first()
    {
        var product = typeof(AlertDefinitionService).Assembly;
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            product, _out, "the IL order of the write-path check and Save inside each AlertDefinitionService method (call offsets)");

        var g = U3IlGraph.For(product);
        var type = typeof(AlertDefinitionService);
        bool Is(U3IlGraph.Call call, string name) => call.Callee.DeclaringType == type && call.Callee.Name == name;

        var savers = new SortedSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var method in I1ConfigStoreAnalyzer.DeclaredMethods(type))
        {
            var calls = g.CallsOf(method);
            var saves = calls.Where(c => Is(c, "Save")).ToList();
            if (saves.Count == 0) continue;
            savers.Add(method.Name);

            var checks = calls.Where(c => Is(c, Check)).ToList();
            if (checks.Count == 0)
                problems.Add($"{method.Name} calls Save and never calls {Check}: it writes this process's alerts over whatever another process saved.");
            else if (checks.Min(c => c.Offset) > saves.Min(c => c.Offset))
                problems.Add($"{method.Name} calls Save BEFORE {Check}: the check must come first, before the id lookup and before any copy.");
        }
        _out.WriteLine("methods of AlertDefinitionService that call Save: " + string.Join(", ", savers));

        foreach (var name in WriterNames)
            Assert.True(savers.Contains(name),
                $"liveness: the walk does not find AlertDefinitionService.{name} calling Save, so this fact reads nothing about it. Found: {string.Join(", ", savers)}");
        Assert.True(problems.Count == 0,
            "A3-5-X1, invariant (X): every method of AlertDefinitionService that calls Save calls " + Check + " first, under the lock.\n"
            + string.Join("\n", problems));
    }
}
