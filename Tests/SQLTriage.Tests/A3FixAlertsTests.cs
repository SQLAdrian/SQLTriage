/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

#pragma warning disable BL0006 // RenderTree types are read on purpose: the test looks at what the page sends to the browser.

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A3 fix round 1, group f2 (brief "A3 gate rulings", UI-01 and UI-02). The
/// REAL pages <c>Pages/Alerts.razor</c> and <c>Pages/AlertsNoc.razor</c>, mounted in a renderer over real services
/// whose files live under this test's own temp folder.
///
/// <para><b>UI-01 (K7).</b> With an alert-definitions.json that exists and did not load, each page carries the
/// standing notice on every tab, the engine line does not read "Engine Running" alone, and the definitions footer
/// does not count "0 of 0". With the definitions loaded there is no notice.</para>
///
/// <para><b>UI-02 (K7a).</b> After a save that did not land, the row's control shows the value on disk IN THE
/// BROWSER. The test does not run a browser. It reads the render batch, which is everything the browser is sent: a
/// control goes back only when the batch after the failed save carries its attribute with the value on disk. At
/// 3f2f263d the handler put the model back and the batch carried nothing, so the control kept what the user typed.</para>
///
/// <para><b>ROUND A3-2.</b> R5 (the UI-01 twin): <c>Pages/CheckValidator.razor</c>, a dev-tools page, carries the same
/// notice above its tabs. R6 (the K7a twin): the four Global Settings inputs of /alerts that save through
/// <c>@bind:after="SaveGlobalDefaults"</c> show the value on disk after a save that did not land. Both are red at the
/// round's base 58957e8a by assertion.</para>
///
/// <para><b>ROUND A3-3 (re-gate A3R-UI-01).</b> The Global Settings grid holds SIX inputs, and R6 named four. The
/// two checkboxes that save through <c>SaveNotificationDefault</c> ("Quiet cause alerts", "Email every alert that
/// notifies") show the value on disk after a save that did not land: red at the round's base 30ab985e by assertion
/// (the model went back, and the batch sent to the browser carried nothing).</para>
///
/// <para><b>ROUND A3-4 (re-check rows A3R2-UI-1, A3R2-UI-2, A3R2-UI-3, R2-MUT-4; brief change A3-4-R1, A3-4-R2).</b>
/// The Global Settings grid edits the page's own COPY of the settings and never holds the service's object. A save
/// that did not land changes nothing in the running service, and the grid then shows what the service holds, another
/// holder's save included. A save that lands sends ONE field on a fresh copy of what the service holds, so another
/// holder's save of any other field survives. An alert that is gone from the store (NothingToWrite) is said and is
/// not shown as saved. Which of these facts the round's base 4973c107 fails is said at each fact: the facts it passes
/// are REGRESSION GUARDS and say so.</para>
///
/// <para><b>ROUND A3-4, THE CONTINUATION (row A3-4-R3).</b> Every save of ONE alert, or of the global settings,
/// goes to the service as ONE field (AlertDefinitionService.UpdateAlertField, UpdateGlobalDefaultsField) and is set on what the
/// service holds NOW; no page changes an object the service holds. So: a row save that lands keeps a Full Edit another
/// holder saved (the six row handlers and the enabled box); the Full Edit form opens on what the service holds; the
/// Check Validator's query save keeps a Full Edit, and says an alert is gone. The service's own facts are in
/// <see cref="A3FixAlertEditTests"/>.</para>
///
/// <para>The pages are not in the community build (buildprofile.targets removes them), so they are found by NAME and
/// a build without them says so and checks nothing (round A3-6, ruling A36C-3: ONLY on the community leg, and only
/// when THE ONE RULE, SQLTriage.Tests.Build.CommunityCompiledOut, proves the page removed; any other absence fails
/// and is named, so no <c>if (m == null) return;</c> below skips anything else). New members are reached by REFLECTION so this file compiles at
/// the base. The call-site fact reads the page's TEXT: that part is a TRIPWIRE, not a guarantee.</para>
/// </summary>
public sealed class A3FixAlertsTests : IDisposable
{
    private static readonly Assembly Product = typeof(AlertDefinitionService).Assembly;

    private const string AlertsPage = "SQLTriage.Pages.Alerts";
    private const string NocPage = "SQLTriage.Pages.AlertsNoc";
    private const string ValidatorPage = "SQLTriage.Pages.CheckValidator";

    private const string DamagedLead =
        "The alert definitions file (alert-definitions.json) could not be read. No alert is in force and none can fire.";

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a3f2-alerts-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = new();
    private readonly List<AlertEvaluationService> _enginesMarkedRunning = new();

    public A3FixAlertsTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var engine in _enginesMarkedRunning)
        {
            try { EngineField("_isRunning").SetValue(engine, false); } catch { /* best effort */ }
        }
        foreach (var d in Enumerable.Reverse(_disposables))
        {
            try { d.Dispose(); } catch { /* best effort */ }
        }
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best effort: the temp folder is the test's own */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    // ── the mounted page ──────────────────────────────────────────────────────────────────────────────────────

    private sealed class Mounted
    {
        public BatchRenderer Renderer = null!;
        public int PageId;
        public ComponentBase Page = null!;
        public Type PageType = null!;
        public AlertDefinitionService Definitions = null!;
        public string DefinitionsPath = "";
        public List<ToastNotification> Toasts = new();
    }

    private static FieldInfo EngineField(string name)
    {
        var field = typeof(AlertEvaluationService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field != null, $"fixture: AlertEvaluationService has no field {name}");
        return field!;
    }

    /// <summary>Mounts the page over real services. <paramref name="damaged"/>: the definitions file exists and
    /// holds text that is not JSON, so it does not load. The engine is never started; it is MARKED running and as
    /// having finished one evaluation, which is all the two pages read of it.</summary>
    private async Task<Mounted?> MountAsync(string pageTypeName, bool damaged)
    {
        var pageType = Product.GetType(pageTypeName);
        if (pageType == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(pageTypeName, _out),
                pageTypeName + " is missing from the product assembly, and the community build is not what removes it (renamed, moved or deleted)");
            return null;
        }

        var runDir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        var defsPath = Path.Combine(runDir, "alert-definitions.json");
        if (damaged) File.WriteAllText(defsPath, "{ \"alerts\": [ this is not json");
        else File.Copy(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"), defsPath);

        var mounted = new Mounted { PageType = pageType, DefinitionsPath = defsPath };
        var broadcast = new ToastBroadcast();
        var toast = new ToastService(broadcast);
        toast.OnShow += n => { lock (mounted.Toasts) mounted.Toasts.Add(n); };

        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
            seats: null, connectionsFilePath: Path.Combine(runDir, "server-connections.json"));
        var settings = new UserSettingsService(Path.Combine(runDir, "user-settings.json"));
        var definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath);
        Assert.Equal(damaged, definitions.IsStoreDamaged);
        mounted.Definitions = definitions;
        var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(runDir, "alert-templates.json"));
        var channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates);
        var cache = new liveQueriesCacheStore(null, null, Path.Combine(runDir, "cache.db"));
        var history = new AlertHistoryService(NullLogger<AlertHistoryService>.Instance, 365, null, Path.Combine(runDir, "alert-history.db"));
        var alerting = new AlertingService(NullLogger<AlertingService>.Instance, Path.Combine(runDir, "alert-thresholds.json"));
        var engine = new AlertEvaluationService(
            NullLogger<AlertEvaluationService>.Instance, definitions, history, alerting, manager, broadcast,
            channels, cache, orchestrator: null!,
            evalFailureStorePath: Path.Combine(runDir, "eval-failures.json"));
        _disposables.Add(cache);
        if ((object)history is IDisposable historyDisposable) _disposables.Add(historyDisposable);
        _disposables.Add(engine);

        EngineField("_isRunning").SetValue(engine, true);
        EngineField("_ticksCompleted").SetValue(engine, 1);
        _enginesMarkedRunning.Add(engine);
        Assert.True(engine.IsRunning && engine.HasCompletedEvaluation, "fixture: the engine could not be marked running");

        var gate = new FeatureGate();
        gate.Register(FeatureRegistrar.DevTools, () => true);
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance);

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        services.AddSingleton(toast);
        services.AddSingleton(manager);
        services.AddSingleton(new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance));
        services.AddSingleton(settings);
        services.AddSingleton<IUserSettingsService>(settings);
        services.AddSingleton<INoPantsGate>(new FakeNoPantsGate(open: true));
        services.AddSingleton(definitions);
        services.AddSingleton(templates);
        services.AddSingleton(channels);
        services.AddSingleton(history);
        services.AddSingleton(alerting);
        services.AddSingleton(engine);
        services.AddSingleton(new AlertBaselineService(NullLogger<AlertBaselineService>.Instance, definitions, manager, cache, settings));
        services.AddSingleton(new XEventService(NullLogger<XEventService>.Instance, manager));
        services.AddSingleton<IFeatureGate>(gate);
        services.AddSingleton(repo);
        services.AddSingleton(new CheckSearchService(repo, NullLogger<CheckSearchService>.Instance));
        services.AddSingleton(new LocalLogService(NullLogger<LocalLogService>.Instance));
        services.AddSingleton(new AuditLogService(Path.Combine(runDir, "audit"), startFlushTimer: false));
        services.AddSingleton<IJSRuntime>(new NoJsRuntime());
        services.AddScoped<IServerContextService>(sp => new ServerContextService(
            sp.GetRequiredService<ServerConnectionManager>(), sp.GetRequiredService<GlobalInstanceSelector>()));
        services.AddSingleton<NavigationManager>(new BootstrapPostureBannerRenderTests.FixedNavigationManager("/"));
        services.AddSingleton(HostEnvironmentInfo.Desktop);
        services.AddSingleton(new RbacService(NullLogger<RbacService>.Instance,
            Path.Combine(runDir, "rbac-config.json"), Path.Combine(runDir, "rbac-users.json")));
        services.AddScoped<AppUserState>();

        var provider = services.BuildServiceProvider();
        _disposables.Add(provider);
        var scope = provider.CreateScope();
        _disposables.Add(scope);

        var renderer = new BatchRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        _disposables.Add(renderer);
        mounted.Renderer = renderer;

        var host = new RootHost(pageType);
        await renderer.Dispatcher.InvokeAsync(() => renderer.MountAsync(host));
        await renderer.Dispatcher.InvokeAsync(() => { });
        renderer.RethrowErrors();

        var (pageId, page) = renderer.ChildOf(host.Id, pageType);
        mounted.PageId = pageId;
        mounted.Page = (ComponentBase)page;
        return mounted;
    }

    private static FieldInfo PageField(Mounted m, string name)
    {
        var field = m.PageType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field != null, $"fixture: {m.PageType.Name} has no field {name}");
        return field!;
    }

    /// <summary>Changes page state on the dispatcher and renders, as a click on the page would.</summary>
    private static async Task Change(Mounted m, Action change)
    {
        var stateHasChanged = typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await m.Renderer.Dispatcher.InvokeAsync(() =>
        {
            change();
            stateHasChanged.Invoke(m.Page, null);
        });
        await m.Renderer.Dispatcher.InvokeAsync(() => { });
        m.Renderer.RethrowErrors();
    }

    private static async Task Dispatch(Mounted m, ulong handler, EventArgs args)
    {
        await m.Renderer.Dispatcher.InvokeAsync(() => m.Renderer.DispatchEventAsync(handler, null, args));
        await m.Renderer.Dispatcher.InvokeAsync(() => { });
        m.Renderer.RethrowErrors();
    }

    // ── UI-01: a definitions file that did not load is never shown as "no alerts" ─────────────────────────────

    /// <summary>Row 1 on /alerts (RED at 3f2f263d): the notice with the store's own recovery sentence on EVERY tab,
    /// the badge, and the definitions footer.</summary>
    [Fact]
    public async Task UI01_the_alerts_page_says_on_every_tab_that_the_definitions_could_not_be_read()
    {
        var m = await MountAsync(AlertsPage, damaged: true);
        if (m == null) return;

        var recovery = m.Definitions.DescribeStoreRecovery();
        Assert.False(string.IsNullOrWhiteSpace(recovery), "fixture: a damaged store has a recovery sentence");

        foreach (var tab in new[] { "active", "config", "history", "definitions", "templates" })
        {
            await Change(m, () => PageField(m, "_activeTab").SetValue(m.Page, tab));
            var text = m.Renderer.TextOf(m.PageId);

            Assert.True(text.Contains(DamagedLead, StringComparison.Ordinal),
                $"UI-01: tab '{tab}' of /alerts does not say the alert definitions file could not be read, while no alert is in force");
            Assert.True(text.Contains(recovery, StringComparison.Ordinal),
                $"UI-01: tab '{tab}' of /alerts does not carry the store's own recovery sentence: {recovery}");
            Assert.Contains("Engine Running, no alert definitions in force", text, StringComparison.Ordinal);

            if (tab == "definitions")
            {
                Assert.DoesNotContain("Showing 0 of 0 alerts", text, StringComparison.Ordinal);
                Assert.Contains("The alert definitions could not be read, so none is listed.", text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>Row 2 on /alerts (as today): definitions loaded, no notice, the plain badge, the counted footer.</summary>
    [Fact]
    public async Task UI01_the_alerts_page_carries_no_notice_when_the_definitions_loaded()
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var count = m.Definitions.GetAllAlerts().Count;
        Assert.True(count > 0, "fixture: the shipped definitions hold alerts");

        await Change(m, () => PageField(m, "_activeTab").SetValue(m.Page, "definitions"));
        var text = m.Renderer.TextOf(m.PageId);

        Assert.DoesNotContain("could not be read", text, StringComparison.Ordinal);
        Assert.DoesNotContain("no alert definitions in force", text, StringComparison.Ordinal);
        Assert.Contains("Engine Running", text, StringComparison.Ordinal);
        Assert.Contains($"Showing {count} of {count} alerts", text, StringComparison.Ordinal);
    }

    /// <summary>Row 1 on /alerts-noc (RED at 3f2f263d): the same notice, the engine line, and no clean claim: with no
    /// definition in force nothing is measured, so the page's proof for "All Clear" is false.</summary>
    [Fact]
    public async Task UI01_the_noc_page_says_the_definitions_could_not_be_read_and_claims_nothing_clean()
    {
        var m = await MountAsync(NocPage, damaged: true);
        if (m == null) return;

        var text = m.Renderer.TextOf(m.PageId);
        Assert.True(text.Contains(DamagedLead, StringComparison.Ordinal),
            "UI-01: /alerts-noc does not say the alert definitions file could not be read, while no alert is in force");
        Assert.Contains(m.Definitions.DescribeStoreRecovery(), text, StringComparison.Ordinal);
        Assert.Contains("Engine running, no alert definitions in force", text, StringComparison.Ordinal);

        Assert.False((bool)PageField(m, "_measuring").GetValue(m.Page)!,
            "UI-01: /alerts-noc still holds its proof for a clean claim (All Clear, OK, No active alerts) while no alert definition is in force");
        Assert.Contains("alert definitions file could not be read",
            (string?)PageField(m, "_notMeasuringReason").GetValue(m.Page) ?? "", StringComparison.Ordinal);
    }

    /// <summary>Row 2 on /alerts-noc (as today): definitions loaded, no notice, and the clean claims keep their proof.</summary>
    [Fact]
    public async Task UI01_the_noc_page_carries_no_notice_when_the_definitions_loaded()
    {
        var m = await MountAsync(NocPage, damaged: false);
        if (m == null) return;

        var text = m.Renderer.TextOf(m.PageId);
        Assert.DoesNotContain("could not be read", text, StringComparison.Ordinal);
        Assert.DoesNotContain("no alert definitions in force", text, StringComparison.Ordinal);
        Assert.Contains("Engine running", text, StringComparison.Ordinal);
        Assert.True((bool)PageField(m, "_measuring").GetValue(m.Page)!, "as today: a running engine that has evaluated is measuring");
    }

    // ── UI-02: after a save that did not land the control shows the value on disk ─────────────────────────────

    /// <summary>The seven controls of a definitions row, in the order the row draws them: what the user enters, the
    /// attribute the browser shows the control's state by, and the value on disk as that attribute carries it.</summary>
    public static IEnumerable<object[]> RowControls() => new[]
    {
        new object[] { 0, "enabled checkbox", false, "checked", "True" },
        new object[] { 1, "severity select", "Warning", "value", "Critical" },
        new object[] { 2, "warning input", "1111", "value", "4321" },
        new object[] { 3, "critical input", "2222", "value", "8765" },
        new object[] { 4, "frequency input", "3330", "value", "7770" },
        new object[] { 5, "next-delay input", "44", "value", "333" },
        new object[] { 6, "send-email checkbox", false, "checked", "True" },
    };

    private static string ModelValue(AlertDefinition alert, int control) => control switch
    {
        0 => alert.Enabled.ToString(),
        1 => alert.Severity,
        2 => Convert.ToString(alert.Thresholds.Warning, CultureInfo.InvariantCulture) ?? "",
        3 => Convert.ToString(alert.Thresholds.Critical, CultureInfo.InvariantCulture) ?? "",
        4 => alert.FrequencySeconds.ToString(CultureInfo.InvariantCulture),
        5 => Convert.ToString(alert.NextAlertDelayMinutes, CultureInfo.InvariantCulture) ?? "",
        6 => alert.SendEmail.ToString(),
        _ => throw new ArgumentOutOfRangeException(nameof(control)),
    };

    /// <summary>
    /// Rows 1 to 3, one fact per control (RED at 3f2f263d on the browser assertion). The write is made to fail the
    /// way ConfigStoreWriteGuardTests does (a folder where the save's temp file goes), which the store reports as
    /// WriteFailed. Then: the failure toast, the model holds the value on disk, AND the batch sent to the browser
    /// carries the control's attribute with the value on disk. Then the save is allowed to work and the new value
    /// stays, with no error.
    /// </summary>
    [Theory]
    [MemberData(nameof(RowControls))]
    public async Task UI02_a_row_control_shows_the_value_on_disk_after_a_save_that_did_not_land(
        int control, string label, object entered, string attribute, string onDisk)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        // One alert, with values no other control of its row shares, saved to disk.
        var alert = m.Definitions.GetAllAlerts()[0];
        alert.Enabled = true;
        alert.Severity = "Critical";
        alert.Thresholds.Warning = 4321;
        alert.Thresholds.Critical = 8765;
        alert.FrequencySeconds = 7770;
        alert.NextAlertDelayMinutes = 333;
        alert.SendEmail = true;
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateAlert(alert));

        await Change(m, () =>
        {
            PageField(m, "_allAlerts").SetValue(m.Page, new List<AlertDefinition> { alert });
            PageField(m, "_activeTab").SetValue(m.Page, "definitions");
        });

        // The save does not land.
        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7,
            $"fixture: the definitions row has {handlers.Count} change handlers, not the 7 this fact knows (enabled, severity, warning, critical, frequency, next delay, send email)");

        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

        lock (m.Toasts) Assert.Contains(m.Toasts, t => t.Type == ToastType.Error);
        Assert.Equal(onDisk, ModelValue(alert, control));
        Assert.True(m.Renderer.SentAttributes.Contains((attribute, onDisk)),
            $"UI-02: after a save that did not land, nothing told the browser to show the {label} with the value on disk "
            + $"({attribute}=\"{onDisk}\"), so the control keeps what the user entered. Sent after the failed save: "
            + (m.Renderer.SentAttributes.Count == 0 ? "nothing" : string.Join(", ", m.Renderer.SentAttributes.Select(a => a.Name + "=" + a.Value))));

        // The save works: the new value stays, and nothing is reported.
        Directory.Delete(m.DefinitionsPath + ".tmp");
        handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7, "fixture: the row redrawn after the failed save lost a change handler");
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        // RE-KEYED in round A3-4 (row A3-4-R3): the new value is read from the STORE. It was read from the object this
        // fact took before the save; a save now puts a new object in place and never changes one a caller holds.
        Assert.Equal(Convert.ToString(entered, CultureInfo.InvariantCulture), ModelValue(m.Definitions.GetAlert(alert.Id)!, control));
    }

    /// <summary>
    /// Row 2, second half: every handler of the row treats RefusedStoreUnreadable as it treats WriteFailed. The
    /// predicate is driven (BEHAVIOUR, reached by reflection: it does not exist at 3f2f263d). That each of the seven
    /// handlers tests its outcome through it and redraws the row is read from the page's TEXT: a TRIPWIRE, not a
    /// guarantee. PREMISE, measured: AlertDefinitionService returns no RefusedStoreUnreadable today (its Save
    /// announces a damaged load and writes), so no real store can drive that arm through a handler.
    /// </summary>
    [Fact]
    public void UI02_every_row_handler_treats_a_refused_save_as_a_failed_one_and_redraws_the_row()
    {
        var pageType = Product.GetType(AlertsPage);
        if (pageType == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(AlertsPage, _out),
                AlertsPage + " is missing from the product assembly, and the community build is not what removes it (renamed, moved or deleted)");
            return;
        }

        var didNotLand = pageType.GetMethod("SaveDidNotLand", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(didNotLand != null,
            "UI-02: Pages/Alerts.razor has no SaveDidNotLand: the row handlers do not share one test of the save's outcome");
        bool For(StoreWriteOutcome outcome) => (bool)didNotLand!.Invoke(null, new object[] { outcome })!;
        Assert.True(For(StoreWriteOutcome.WriteFailed));
        Assert.True(For(StoreWriteOutcome.RefusedStoreUnreadable));
        Assert.False(For(StoreWriteOutcome.Saved));
        Assert.False(For(StoreWriteOutcome.NothingToWrite));

        var page = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Alerts.razor"));
        foreach (var handler in new[]
                 {
                     "private void OnSeverityChanged(", "private void OnWarningThresholdChanged(", "private void OnCriticalThresholdChanged(",
                     "private void OnFrequencySecondsChanged(", "private void OnNextAlertDelayChanged(", "private void OnSendEmailChanged(",
                     "private void ToggleAlert(",
                 })
        {
            var body = Member(page, handler);
            Assert.True(body.Contains("SaveDidNotLand(", StringComparison.Ordinal),
                $"UI-02: {handler}...) does not test its save through SaveDidNotLand, so a refused save is not handled as a failed one");
            Assert.True(body.Contains("RedrawRow(alert);", StringComparison.Ordinal),
                $"UI-02: {handler}...) does not redraw the row after a save that did not land");
            Assert.DoesNotContain("== StoreWriteOutcome.WriteFailed", body, StringComparison.Ordinal);
        }

        Assert.Equal(2, Regex.Matches(page, Regex.Escape("<tr @key=\"RowKey(alert)\"")).Count);
    }

    // ── A3-2-R5, the UI-01 twin: the dev-tools Check Validator lists the alert definitions too ─────────────────

    /// <summary>Row 1 on /check-validator (RED at 58957e8a): the page is past its licence and role gates, and it
    /// carries the same notice as /alerts, with the store's own recovery sentence.</summary>
    [Fact]
    public async Task UI01_the_check_validator_says_the_definitions_could_not_be_read()
    {
        var m = await MountAsync(ValidatorPage, damaged: true);
        if (m == null) return;

        var text = m.Renderer.TextOf(m.PageId);
        Assert.True(text.Contains("Check Validator", StringComparison.Ordinal),
            "fixture: /check-validator did not render past its dev-tools and role gates, so nothing of the notice can be read");
        Assert.True(text.Contains(DamagedLead, StringComparison.Ordinal),
            "UI-01: /check-validator does not say the alert definitions file could not be read, while its Alerts tab lists nothing");
        Assert.Contains(m.Definitions.DescribeStoreRecovery(), text, StringComparison.Ordinal);
    }

    /// <summary>Row 2 on /check-validator (as today): definitions loaded, no notice.</summary>
    [Fact]
    public async Task UI01_the_check_validator_carries_no_notice_when_the_definitions_loaded()
    {
        var m = await MountAsync(ValidatorPage, damaged: false);
        if (m == null) return;

        var text = m.Renderer.TextOf(m.PageId);
        Assert.True(text.Contains("Check Validator", StringComparison.Ordinal),
            "fixture: /check-validator did not render past its dev-tools and role gates");
        Assert.DoesNotContain("could not be read", text, StringComparison.Ordinal);
        Assert.DoesNotContain("No alert is in force", text, StringComparison.Ordinal);
    }

    // ── A3-2-R6, the K7a twin: the four Global Settings inputs bound with @bind:after ─────────────────────────

    /// <summary>The four inputs, in the order the settings grid draws them: what the user enters, the attribute the
    /// browser shows the control's state by, and the value on disk as that attribute carries it.</summary>
    public static IEnumerable<object[]> GlobalSettingControls() => new[]
    {
        new object[] { 0, "reminder input", "999", "value", "1234" },
        new object[] { 1, "auto-acknowledge input", "99", "value", "67" },
        new object[] { 2, "retention input", "600", "value", "456" },
        new object[] { 3, "enabled checkbox", false, "checked", "True" },
    };

    private static string GlobalValue(AlertGlobalDefaults defaults, int control) => control switch
    {
        0 => defaults.CooldownMinutes.ToString(CultureInfo.InvariantCulture),
        1 => defaults.AutoAcknowledgeHours.ToString(CultureInfo.InvariantCulture),
        2 => defaults.RetentionDays.ToString(CultureInfo.InvariantCulture),
        3 => defaults.Enabled.ToString(),
        _ => throw new ArgumentOutOfRangeException(nameof(control)),
    };

    /// <summary>The onchange handler of one of the four inputs as the page draws it now. The three number inputs are
    /// found by the value they show; the enabled checkbox is the input drawn right after the retention input.</summary>
    private static ulong GlobalSettingHandler(Mounted m, int control)
    {
        var inputs = m.Renderer.InputsWithChangeHandler(m.PageId);
        int Showing(string value) => inputs.FindIndex(i => i.Attributes.TryGetValue("value", out var v) && v == value);
        var at = control switch { 0 => Showing("1234"), 1 => Showing("67"), 2 => Showing("456"), _ => Showing("456") + 1 };
        Assert.True(Showing("456") >= 0 && at >= 0 && at < inputs.Count,
            $"fixture: the Global Settings input {control} was not found on the config tab ({inputs.Count} inputs with a change handler)");
        if (control == 3)
            Assert.True(inputs[at].Attributes.TryGetValue("type", out var type) && type == "checkbox",
                "fixture: the input drawn after the retention input is not the enabled checkbox");
        return inputs[at].OnChange;
    }

    /// <summary>
    /// The two rows of ruling A3-2-R6, one fact per input (RED at 58957e8a: the model kept the unsaved value). Row 1,
    /// the save fails (WriteFailed, made the way the row facts above make it): the failure toast, the model holds
    /// the value on disk, and the batch sent to the browser carries the input's attribute with the value on disk.
    /// Row 2, the save works: the new value stays and nothing is reported.
    /// </summary>
    [Theory]
    [MemberData(nameof(GlobalSettingControls))]
    public async Task K7a_a_global_setting_shows_the_value_on_disk_after_a_save_that_did_not_land(
        int control, string label, object entered, string attribute, string onDisk)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        // Values no other input of the grid shares, saved to disk, then loaded by the page.
        var defaults = m.Definitions.GetGlobalDefaults();
        defaults.CooldownMinutes = 1234;
        defaults.AutoAcknowledgeHours = 67;
        defaults.RetentionDays = 456;
        defaults.Enabled = true;
        defaults.QuietCauseAlerts = false;
        defaults.EmailNotifyingAlerts = false;
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateGlobalDefaults(defaults));

        var loadData = m.PageType.GetMethod("LoadData", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(loadData != null, "fixture: Pages/Alerts.razor has no LoadData");
        await Change(m, () =>
        {
            loadData!.Invoke(m.Page, null);
            PageField(m, "_activeTab").SetValue(m.Page, "config");
        });

        // Row 1: the save does not land.
        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        var handler = GlobalSettingHandler(m, control);
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = entered });

        lock (m.Toasts)
            Assert.Contains(m.Toasts, t => t.Type == ToastType.Error && (t.Title + " " + t.Message).Contains("Nothing was saved", StringComparison.Ordinal));
        Assert.True(onDisk == GlobalValue(m.Definitions.GetGlobalDefaults(), control),
            $"K7a: after a save that did not land, the {label} still holds the unsaved value "
            + $"({GlobalValue(m.Definitions.GetGlobalDefaults(), control)}), not the value on disk ({onDisk})");
        Assert.True(m.Renderer.SentAttributes.Contains((attribute, onDisk)),
            $"K7a: after a save that did not land, nothing told the browser to show the {label} with the value on disk "
            + $"({attribute}=\"{onDisk}\"), so the control keeps what the user entered. Sent after the failed save: "
            + (m.Renderer.SentAttributes.Count == 0 ? "nothing" : string.Join(", ", m.Renderer.SentAttributes.Select(a => a.Name + "=" + a.Value))));

        // Row 2: the save works. The new value stays, and nothing is reported.
        Directory.Delete(m.DefinitionsPath + ".tmp");
        handler = GlobalSettingHandler(m, control);
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = entered });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        Assert.Equal(Convert.ToString(entered, CultureInfo.InvariantCulture), GlobalValue(m.Definitions.GetGlobalDefaults(), control));
    }

    // ── B0-1 (lane b0-1-alert-settings-fix, 2026-12-03): a Global Settings number outside its input's range ──────

    /// <summary>Each number input of the grid with an emptied box, 0 and its max + 1. The ranges are AlertGlobalRanges,
    /// the same constants the inputs draw as min and max.</summary>
    public static IEnumerable<object[]> GlobalSettingOutOfRange() =>
        from c in new[] { (0, AlertGlobalRanges.ReminderMax), (1, AlertGlobalRanges.AutoAcknowledgeMax), (2, AlertGlobalRanges.RetentionMax) }
        from entered in new[] { "", "0", (c.Item2 + 1).ToString(CultureInfo.InvariantCulture) }
        select new object[] { c.Item1, entered };

    /// <summary>
    /// B0-1: an emptied box bound 0 and SaveGlobalDefaults saved it; the engine then purged or acknowledged every
    /// alert. Now nothing is written (service and file unchanged), a warning toast names the range, no success toast
    /// shows, and the browser is sent the saved value again. A value in range still saves (K7a row 2 above).
    /// </summary>
    [Theory]
    [MemberData(nameof(GlobalSettingOutOfRange))]
    public async Task B0_1_a_global_number_outside_its_range_is_not_saved_and_the_box_shows_the_saved_value(int control, string entered)
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;
        var held = GlobalValue(m.Definitions.GetGlobalDefaults(), control);
        var fileBefore = File.ReadAllText(m.DefinitionsPath);

        var handler = GlobalSettingHandler(m, control);
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = entered });

        Assert.True(held == GlobalValue(m.Definitions.GetGlobalDefaults(), control),
            $"B0-1: '{entered}' in Global Settings input {control} changed the service to {GlobalValue(m.Definitions.GetGlobalDefaults(), control)} (was {held})");
        Assert.True(fileBefore == File.ReadAllText(m.DefinitionsPath), $"B0-1: '{entered}' in Global Settings input {control} was written to the file");
        Assert.Equal(held, GlobalValue((AlertGlobalDefaults)PageField(m, "_globalDefaults").GetValue(m.Page)!, control));
        lock (m.Toasts)
        {
            Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Success);
            Assert.True(m.Toasts.Any(t => t.Type == ToastType.Warning && t.Title.StartsWith("Not saved: ", StringComparison.Ordinal) && t.Title.Contains(" must be from ", StringComparison.Ordinal)),
                $"B0-1: no 'Not saved: ... must be from ...' warning for '{entered}'. Toasts: " + string.Join(" | ", m.Toasts.Select(t => t.Type + ": " + t.Title)));
        }
        Assert.True(m.Renderer.SentAttributes.Contains(("value", held)),
            $"B0-1: after the refusal the browser was not sent the saved value {held}, so the box keeps '{entered}'");
    }

    // ── A3R-UI-01 (round A3-3): the other two inputs of the Global Settings grid ─────────────────────────────

    private static bool? NotificationDefault(AlertGlobalDefaults defaults, int control) =>
        control == 0 ? defaults.QuietCauseAlerts : defaults.EmailNotifyingAlerts;

    /// <summary>The onchange handler of one of the two notification checkboxes as the page draws it now. The grid
    /// draws, after the retention input (found by the value it shows): the enabled checkbox, "Quiet cause alerts",
    /// then "Email every alert that notifies". The fixture stores the checkbox under test as the ONLY ticked box of
    /// the grid, so the input picked must be a checkbox that shows checked.</summary>
    private static ulong NotificationDefaultHandler(Mounted m, int control, bool mustShowChecked)
    {
        var inputs = m.Renderer.InputsWithChangeHandler(m.PageId);
        var retention = inputs.FindIndex(i => i.Attributes.TryGetValue("value", out var v) && v == "456");
        var at = retention + 2 + control;
        Assert.True(retention >= 0 && at < inputs.Count,
            $"fixture: the notification checkbox {control} was not found on the config tab ({inputs.Count} inputs with a change handler)");
        Assert.True(inputs[at].Attributes.TryGetValue("type", out var type) && type == "checkbox",
            "fixture: the input picked for the notification default is not a checkbox");
        if (mustShowChecked)
            Assert.True(inputs[at].Attributes.TryGetValue("checked", out var shown) && shown == "True",
                "fixture: the checkbox picked does not show the ticked value the fixture stored, so it is not the one under test");
        return inputs[at].OnChange;
    }

    /// <summary>
    /// The shape rows of re-gate A3R-UI-01, one fact per checkbox (RED at 30ab985e on the browser assertion: the
    /// handler put the model back and gave the grid no new key, so the batch carried nothing and the box kept the
    /// user's click beside a word that read "On"). On disk the checkbox under test is ticked and no other checkbox of
    /// the grid is, so <c>checked="True"</c> in the batch can only be that box. Row 1, the save fails (WriteFailed,
    /// made the way the facts above make it): the failure toast, the model holds the value on disk, and the batch
    /// sent to the browser carries the box ticked. Row 2, the save works: the new value stays, the other checkbox is
    /// untouched, and nothing is reported.
    /// </summary>
    [Theory]
    [InlineData(0, "Quiet cause alerts checkbox")]
    [InlineData(1, "Email every alert that notifies checkbox")]
    public async Task A3R_UI01_a_notification_default_checkbox_shows_the_value_on_disk_after_a_save_that_did_not_land(int control, string label)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var defaults = m.Definitions.GetGlobalDefaults();
        defaults.CooldownMinutes = 1234;
        defaults.AutoAcknowledgeHours = 67;
        defaults.RetentionDays = 456;
        defaults.Enabled = false;
        defaults.QuietCauseAlerts = control == 0;
        defaults.EmailNotifyingAlerts = control == 1;
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateGlobalDefaults(defaults));

        var loadData = m.PageType.GetMethod("LoadData", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(loadData != null, "fixture: Pages/Alerts.razor has no LoadData");
        await Change(m, () =>
        {
            loadData!.Invoke(m.Page, null);
            PageField(m, "_activeTab").SetValue(m.Page, "config");
        });

        // Row 1: the user unticks the box and the save does not land.
        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        var handler = NotificationDefaultHandler(m, control, mustShowChecked: true);
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = false });

        lock (m.Toasts)
            Assert.Contains(m.Toasts, t => t.Type == ToastType.Error && (t.Title + " " + t.Message).Contains("Nothing was saved", StringComparison.Ordinal));
        Assert.True(NotificationDefault(m.Definitions.GetGlobalDefaults(), control) == true,
            $"A3R-UI-01: after a save that did not land, the {label} still holds the unsaved value in the model, not the value on disk (ticked)");
        Assert.True(m.Renderer.SentAttributes.Contains(("checked", "True")),
            $"A3R-UI-01: after a save that did not land, nothing told the browser to show the {label} ticked, as it is on disk, "
            + "so the box keeps the user's click. Sent after the failed save: "
            + (m.Renderer.SentAttributes.Count == 0 ? "nothing" : string.Join(", ", m.Renderer.SentAttributes.Select(a => a.Name + "=" + a.Value))));

        // Row 2: the save works. The new value stays, the other checkbox is untouched, and nothing is reported.
        Directory.Delete(m.DefinitionsPath + ".tmp");
        handler = NotificationDefaultHandler(m, control, mustShowChecked: true);
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = false });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        Assert.True(NotificationDefault(m.Definitions.GetGlobalDefaults(), control) == false,
            $"as today: a save of the {label} that worked keeps the new value");
        Assert.True(NotificationDefault(m.Definitions.GetGlobalDefaults(), 1 - control) == false,
            "fixture: the save changed the other notification checkbox, so the handler picked was not the one under test");
    }

    /// <summary>
    /// Re-gate A3R-UI-01, the outcome test: SaveNotificationDefault treats RefusedStoreUnreadable as it treats
    /// WriteFailed, through SaveDidNotLand (driven as BEHAVIOUR in the UI-02 fact above), and asks for the new grid
    /// key. Read from the page's TEXT: a TRIPWIRE, not a guarantee, for the reason that fact gives (no real store
    /// returns RefusedStoreUnreadable today, so nothing can drive that arm through the handler). RED at 30ab985e: the
    /// handler tested <c>== StoreWriteOutcome.WriteFailed</c> alone. RE-KEYED in round A3-4 (row A3R2-UI-1): the new
    /// grid key comes with a re-read of the service (RereadGlobalDefaults), where it came with the values the page
    /// remembered (ShowGlobalDefaultsOnDisk, deleted). RED at 4973c107 on that assertion.
    /// </summary>
    [Fact]
    public void A3R_UI01_source_text_the_notification_default_save_tests_its_outcome_through_SaveDidNotLand()
    {
        if (Product.GetType(AlertsPage) == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(AlertsPage, _out),
                AlertsPage + " is missing from the product assembly, and the community build is not what removes it (renamed, moved or deleted)");
            return;
        }

        var page = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Alerts.razor"));
        var body = Member(page, "private void SaveNotificationDefault(");
        Assert.True(body.Contains("if (SaveDidNotLand(outcome))", StringComparison.Ordinal),
            "A3R-UI-01: SaveNotificationDefault does not test its save through SaveDidNotLand, so a refused save is not handled as a failed one");
        Assert.True(body.Contains("RereadGlobalDefaults();", StringComparison.Ordinal),
            "A3R-UI-01: SaveNotificationDefault does not read the service again and ask for a new settings grid key after a save that did not land");
        Assert.DoesNotContain("== StoreWriteOutcome.WriteFailed", body, StringComparison.Ordinal);
    }

    /// <summary>A member of the page's @code block: from its signature to the next member at the same indent.</summary>
    private static string Member(string text, string signature)
    {
        var start = text.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Pages/Alerts.razor: '{signature}' was not found");
        var from = start + signature.Length;
        var ends = new[] { "\n    private ", "\n    public ", "\n    protected ", "\n    internal ", "\n    /// " }
            .Select(marker => text.IndexOf(marker, from, StringComparison.Ordinal))
            .Where(i => i >= 0)
            .ToList();
        var end = ends.Count == 0 ? text.Length : ends.Min();
        return text.Substring(start, end - start);
    }

    // ── Round A3-4: the Global Settings grid edits a copy ─────────────────────────────────────────────────────

    private static AlertGlobalDefaults PageGlobalDefaults(Mounted m) =>
        (AlertGlobalDefaults)PageField(m, "_globalDefaults").GetValue(m.Page)!;

    /// <summary>The page over a store whose global settings no two inputs of the grid share (reminder 1234,
    /// auto-acknowledge 67, retention 456, enabled off, quiet cause alerts on, email off), saved, loaded by the page,
    /// with the config tab shown. The quiet cause checkbox is the only ticked box of the grid.</summary>
    private async Task<Mounted?> MountGlobalSettingsAsync()
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return null;

        var defaults = m.Definitions.GetGlobalDefaults();
        defaults.CooldownMinutes = 1234;
        defaults.AutoAcknowledgeHours = 67;
        defaults.RetentionDays = 456;
        defaults.Enabled = false;
        defaults.QuietCauseAlerts = true;
        defaults.EmailNotifyingAlerts = false;
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateGlobalDefaults(defaults));

        var loadData = m.PageType.GetMethod("LoadData", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(loadData != null, "fixture: Pages/Alerts.razor has no LoadData");
        await Change(m, () =>
        {
            loadData!.Invoke(m.Page, null);
            PageField(m, "_activeTab").SetValue(m.Page, "config");
        });
        return m;
    }

    /// <summary>ANOTHER HOLDER of the store saves a global setting after the page loaded. <paramref name="inPlace"/>:
    /// it writes the service's own object, the way /alerts did before round A3-4. Otherwise it writes a copy that
    /// REPLACES the service's object, the way AlertNotificationDefaults.Decide and SetCommunityChecks write, and the
    /// way /alerts writes from round A3-4 on.</summary>
    private static void SecondHolderSaves(Mounted m, bool inPlace, Action<AlertGlobalDefaults> change)
    {
        var live = m.Definitions.GetGlobalDefaults();
        var next = inPlace
            ? live
            : System.Text.Json.JsonSerializer.Deserialize<AlertGlobalDefaults>(System.Text.Json.JsonSerializer.Serialize(live))!;
        change(next);
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateGlobalDefaults(next));
    }

    /// <summary>The global settings as the FILE holds them now.</summary>
    private static System.Text.Json.JsonElement FileGlobalDefaults(Mounted m)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(m.DefinitionsPath));
        return doc.RootElement.GetProperty("globalDefaults").Clone();
    }

    /// <summary>The handler of the input under test as the page draws it now: the quiet cause checkbox (which must
    /// show ticked when <paramref name="quietShowsTicked"/>), or the retention number input.</summary>
    private static ulong GlobalInputHandler(Mounted m, string input, bool quietShowsTicked) =>
        input == "checkbox" ? NotificationDefaultHandler(m, 0, mustShowChecked: quietShowsTicked) : GlobalSettingHandler(m, 2);

    private static object GlobalInputEntry(string input) => input == "checkbox" ? false : "600";

    private static string Sent(Mounted m) =>
        m.Renderer.SentAttributes.Count == 0 ? "nothing" : string.Join(", ", m.Renderer.SentAttributes.Select(a => a.Name + "=" + a.Value));

    /// <summary>
    /// Rows A3R2-UI-1 and A3R2-UI-2 (ONE class), the two-session rows: the page loaded, ANOTHER HOLDER then saved the
    /// reminder period (2222), and the page's save of a DIFFERENT field does not land. Required: the failure toast;
    /// the running service still holds the other holder's 2222 and its own stored values (nothing of the failed save,
    /// and nothing the page remembered); the page's copy and the batch sent to the browser show 2222. Then the page's
    /// next save lands: the service and the FILE hold 2222 plus the one edit. One row for a checkbox
    /// (SaveNotificationDefault) and one for a number input (SaveGlobalDefaults), each with both kinds of second
    /// holder. RED at 4973c107 by assertion, all four rows (read, not run by the builder): with a holder that wrote in
    /// place the page put the reminder it remembered (1234) back into the service's object; with a holder that
    /// replaced the object the page kept its old object, so the grid showed 1234.
    /// </summary>
    [Theory]
    [InlineData("checkbox", true)]
    [InlineData("checkbox", false)]
    [InlineData("number", true)]
    [InlineData("number", false)]
    public async Task A3_4_a_global_save_that_did_not_land_changes_nothing_in_the_service_and_the_grid_shows_what_it_holds(
        string input, bool secondHolderInPlace)
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;

        SecondHolderSaves(m, secondHolderInPlace, d => d.CooldownMinutes = 2222);

        // The page's save of another field does not land.
        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        var handler = GlobalInputHandler(m, input, quietShowsTicked: true);
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = GlobalInputEntry(input) });

        lock (m.Toasts)
            Assert.Contains(m.Toasts, t => t.Type == ToastType.Error && (t.Title + " " + t.Message).Contains("Nothing was saved", StringComparison.Ordinal));
        var held = m.Definitions.GetGlobalDefaults();
        Assert.True(held.CooldownMinutes == 2222,
            $"A3R2-UI-1: after a save on /alerts that did not land, the RUNNING SERVICE holds reminder {held.CooldownMinutes}, "
            + "not the 2222 another holder saved. A failed save must change nothing in the service.");
        Assert.True(held.AutoAcknowledgeHours == 67 && held.RetentionDays == 456 && !held.Enabled
                    && held.QuietCauseAlerts == true && held.EmailNotifyingAlerts == false,
            "A3R2-UI-1: after a save on /alerts that did not land, the running service does not hold its stored values: "
            + $"auto-acknowledge {held.AutoAcknowledgeHours}, retention {held.RetentionDays}, enabled {held.Enabled}, "
            + $"quiet {held.QuietCauseAlerts}, email {held.EmailNotifyingAlerts}");
        Assert.True(PageGlobalDefaults(m).CooldownMinutes == 2222,
            $"A3R2-UI-1: after a save that did not land, the page's copy holds reminder {PageGlobalDefaults(m).CooldownMinutes}, "
            + "not what the service holds now (2222)");
        Assert.True(m.Renderer.SentAttributes.Contains(("value", "2222")),
            "A3R2-UI-1: after a save that did not land, nothing told the browser to show the reminder the service holds now "
            + "(value=\"2222\"). Sent after the failed save: " + Sent(m));

        // The page's next save lands: the other holder's value plus the one edit, in the service and in the file.
        Directory.Delete(m.DefinitionsPath + ".tmp");
        handler = GlobalInputHandler(m, input, quietShowsTicked: true);
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = GlobalInputEntry(input) });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        held = m.Definitions.GetGlobalDefaults();
        var file = FileGlobalDefaults(m);
        Assert.True(held.CooldownMinutes == 2222 && file.GetProperty("cooldownMinutes").GetInt32() == 2222,
            $"A3R2-UI-1: the next good save wrote reminder {held.CooldownMinutes} (file {file.GetProperty("cooldownMinutes").GetInt32()}), "
            + "not the 2222 another holder saved");
        if (input == "checkbox")
            Assert.True(held.QuietCauseAlerts == false && !file.GetProperty("quietCauseAlerts").GetBoolean() && held.RetentionDays == 456,
                "as today: a save of the quiet cause checkbox that worked stores the new value and no other field");
        else
            Assert.True(held.RetentionDays == 600 && file.GetProperty("retentionDays").GetInt32() == 600 && held.QuietCauseAlerts == true,
                "as today: a save of the retention input that worked stores the new value and no other field");
    }

    /// <summary>
    /// Brief change A3-4-R1, the LOST UPDATE rows: the page loaded, another holder then saved the reminder period
    /// (2222, landed), and the page's save of a DIFFERENT field LANDS. Required: the service and the file hold the
    /// other holder's 2222 AND the page's one edit, and the page's grid shows both. The handler sends ONE field on a
    /// fresh copy of what the service holds, never the page's whole copy.
    /// <para>WHAT THE BASE 4973c107 DOES (read, not run by the builder). The two rows whose second holder wrote IN
    /// PLACE are REGRESSION GUARDS, not red-first rows: the base held the service's own object, so it saw the 2222
    /// and passes. The two rows whose second holder REPLACED the object (the way AlertNotificationDefaults writes)
    /// fail at the base by assertion: the page sent its old object whole and wrote reminder 1234 over the 2222.</para>
    /// </summary>
    [Theory]
    [InlineData("checkbox", true)]
    [InlineData("checkbox", false)]
    [InlineData("number", true)]
    [InlineData("number", false)]
    public async Task A3_4_a_global_save_that_lands_changes_only_its_own_field(string input, bool secondHolderInPlace)
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;

        SecondHolderSaves(m, secondHolderInPlace, d => d.CooldownMinutes = 2222);

        var handler = GlobalInputHandler(m, input, quietShowsTicked: true);
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = GlobalInputEntry(input) });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var held = m.Definitions.GetGlobalDefaults();
        var file = FileGlobalDefaults(m);
        Assert.True(held.CooldownMinutes == 2222 && file.GetProperty("cooldownMinutes").GetInt32() == 2222,
            $"A3-4-R1 (lost update): the page saved ONE other field and the reminder another holder saved (2222) is now "
            + $"{held.CooldownMinutes} in the service and {file.GetProperty("cooldownMinutes").GetInt32()} in the file. "
            + "A save sends its own field on a fresh copy of what the service holds, never the page's whole copy.");
        if (input == "checkbox")
            Assert.True(held.QuietCauseAlerts == false && !file.GetProperty("quietCauseAlerts").GetBoolean(),
                "A3-4-R1: the page's own edit (quiet cause alerts off) did not land in the service and the file");
        else
            Assert.True(held.RetentionDays == 600 && file.GetProperty("retentionDays").GetInt32() == 600,
                "A3-4-R1: the page's own edit (retention 600) did not land in the service and the file");
        Assert.True(held.AutoAcknowledgeHours == 67 && !held.Enabled && held.EmailNotifyingAlerts == false
                    && (input == "checkbox" ? held.RetentionDays == 456 : held.QuietCauseAlerts == true),
            "A3-4-R1: a save of one field changed another field of the global settings");

        var page = PageGlobalDefaults(m);
        Assert.True(page.CooldownMinutes == 2222 && (input == "checkbox" ? page.QuietCauseAlerts == false : page.RetentionDays == 600),
            $"A3-4-R1: after the save the page's copy does not show both values (reminder {page.CooldownMinutes})");
        Assert.True(m.Renderer.SentAttributes.Contains(("value", "2222")),
            "A3-4-R1: after the save nothing told the browser to show the reminder another holder saved (value=\"2222\"). Sent: " + Sent(m));
    }

    /// <summary>
    /// Brief change A3-4-R1, the SAME FIELD row: another holder saved retention 700 (landed), and the page then saves
    /// retention 600 and lands. The page's value wins (the last writer), in the service and the file, and no other
    /// field changes. REGRESSION GUARD: the base 4973c107 passes this (read, not run by the builder).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A3_4_a_global_save_of_the_same_field_wins_as_the_last_writer_and_changes_no_other_field(bool secondHolderInPlace)
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;

        SecondHolderSaves(m, secondHolderInPlace, d => d.RetentionDays = 700);

        // The page still draws the retention it loaded (456): the input is found by that value.
        var handler = GlobalSettingHandler(m, 2);
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = "600" });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var held = m.Definitions.GetGlobalDefaults();
        var file = FileGlobalDefaults(m);
        Assert.True(held.RetentionDays == 600 && file.GetProperty("retentionDays").GetInt32() == 600,
            $"A3-4-R1: the page's retention (600) did not win as the last writer: service {held.RetentionDays}, file {file.GetProperty("retentionDays").GetInt32()}");
        Assert.True(held.CooldownMinutes == 1234 && held.AutoAcknowledgeHours == 67 && !held.Enabled
                    && held.QuietCauseAlerts == true && held.EmailNotifyingAlerts == false,
            "A3-4-R1: a save of the retention input changed another field of the global settings");
    }

    /// <summary>
    /// Invariant 3 of the Global Settings grid (rows A3R2-UI-1 and A3R2-UI-2): the page NEVER holds the service's
    /// object. Checked after LoadData, after a save that did not land (a number input, then a checkbox) and after a
    /// save that landed (a checkbox, then a number input). Also the edit-buffer row: what @bind wrote into the page's
    /// copy before a save that did not land never reached the service. RED at 4973c107 by assertion on the first
    /// check: LoadData took the service's own object (read, not run by the builder).
    /// </summary>
    [Fact]
    public async Task A3_4_the_page_never_holds_the_services_global_defaults_object()
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;

        void NotTheServicesObject(string when) =>
            Assert.False(ReferenceEquals(PageGlobalDefaults(m), m.Definitions.GetGlobalDefaults()),
                $"A3R2-UI-1: {when}, the page's _globalDefaults IS the service's own object. The grid's @bind then writes "
                + "what the user types straight into the running service, before any save and whatever the save's outcome.");

        NotTheServicesObject("after LoadData");

        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        await Dispatch(m, GlobalInputHandler(m, "number", quietShowsTicked: true), new ChangeEventArgs { Value = "600" });
        NotTheServicesObject("after a number input's save that did not land");
        Assert.True(m.Definitions.GetGlobalDefaults().RetentionDays == 456,
            $"A3R2-UI-2: the retention the user entered (600) reached the running service ({m.Definitions.GetGlobalDefaults().RetentionDays}) though its save did not land");
        await Dispatch(m, GlobalInputHandler(m, "checkbox", quietShowsTicked: true), new ChangeEventArgs { Value = false });
        NotTheServicesObject("after a checkbox's save that did not land");
        Assert.True(m.Definitions.GetGlobalDefaults().QuietCauseAlerts == true,
            "A3R2-UI-1: the unticked quiet cause checkbox reached the running service though its save did not land");

        Directory.Delete(m.DefinitionsPath + ".tmp");
        await Dispatch(m, GlobalInputHandler(m, "checkbox", quietShowsTicked: true), new ChangeEventArgs { Value = false });
        NotTheServicesObject("after a checkbox's save that landed");
        await Dispatch(m, GlobalInputHandler(m, "number", quietShowsTicked: false), new ChangeEventArgs { Value = "600" });
        NotTheServicesObject("after a number input's save that landed");
        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error && !(t.Title + " " + t.Message).Contains("Nothing was saved", StringComparison.Ordinal));
        Assert.True(m.Definitions.GetGlobalDefaults().RetentionDays == 600 && m.Definitions.GetGlobalDefaults().QuietCauseAlerts == false,
            "fixture: the two saves that landed did not store their values, so the last two checks looked at nothing");
    }

    /// <summary>
    /// Rows A3R2-UI-1 and A3R2-UI-2, the call sites, read from the page's TEXT: a TRIPWIRE, not a guarantee (the
    /// behaviour facts above are the guard). LoadData takes a copy; each of the two Global Settings handlers hands
    /// the service ONE field per input and never an object of the page; each re-reads the service after a save that
    /// did not land, and takes a fresh copy after one that landed; and the page keeps no remembered values. RED at
    /// 4973c107 by assertion. RE-KEYED in the round's continuation (row A3-4-R3): the handlers call
    /// AlertDefinitionService.UpdateGlobalDefaultsField with one assignment, where the first build made a fresh copy on the
    /// page and sent it whole.
    /// </summary>
    [Fact]
    public void A3_4_source_text_the_global_settings_handlers_send_a_fresh_copy_and_reread_the_service()
    {
        if (Product.GetType(AlertsPage) == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(AlertsPage, _out),
                AlertsPage + " is missing from the product assembly, and the community build is not what removes it (renamed, moved or deleted)");
            return;
        }

        var page = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Alerts.razor"));

        var loadData = Member(page, "private void LoadData(");
        Assert.True(loadData.Contains("_globalDefaults = FreshGlobalDefaults();", StringComparison.Ordinal),
            "A3R2-UI-1: LoadData does not take a copy of the service's global settings (FreshGlobalDefaults)");
        Assert.DoesNotContain("_globalDefaults = Definitions.GetGlobalDefaults()", page, StringComparison.Ordinal);

        foreach (var handler in new[] { "private void SaveNotificationDefault(", "private void SaveGlobalDefaults(" })
        {
            var body = Member(page, handler);
            var inputs = handler.Contains("SaveGlobalDefaults", StringComparison.Ordinal) ? 4 : 2;
            var oneField = Regex.Matches(body, Regex.Escape("Definitions.UpdateGlobalDefaultsField(d => d.")).Count;
            Assert.True(oneField == inputs && Regex.Matches(body, Regex.Escape("UpdateGlobalDefaultsField(")).Count == inputs,
                $"A3-4-R3: {handler}...) does not hand the service ONE field for each of its {inputs} inputs "
                + $"(Definitions.UpdateGlobalDefaultsField(d => d.<field> = ...)): {oneField} such call(s)");
            Assert.DoesNotContain("UpdateGlobalDefaults(", body, StringComparison.Ordinal);
            Assert.True(body.Contains("_globalDefaults = FreshGlobalDefaults();", StringComparison.Ordinal),
                $"A3-4-R3: {handler}...) does not take a fresh copy of what the service holds after a save that landed");
            Assert.True(body.Contains("if (SaveDidNotLand(outcome))", StringComparison.Ordinal),
                $"A3R2-UI-1: {handler}...) does not test its save through SaveDidNotLand");
            Assert.True(body.Contains("RereadGlobalDefaults();", StringComparison.Ordinal),
                $"A3R2-UI-1: {handler}...) does not read the service again after a save that did not land");
            Assert.DoesNotContain("== StoreWriteOutcome.WriteFailed", body, StringComparison.Ordinal);
        }

        // No remembered values: the members that put them back are gone.
        Assert.DoesNotContain("ShowGlobalDefaultsOnDisk", page, StringComparison.Ordinal);
        Assert.DoesNotContain("_globalDefaultsOnDisk", page, StringComparison.Ordinal);
    }

    // ── Round A3-4: an alert that is gone from the store was not saved (R2-MUT-4), and SaveEdit (A3R2-UI-3) ────

    private const string AlertGone = "The alert is no longer in the definitions file. Reload the page.";

    /// <summary>Ruling A3R4-MUT-2 (round A3-5): the WHOLE toast when the alert is gone from the store. No write was
    /// tried, so it carries no sentence about the disk, a locked file or permissions.</summary>
    private const string AlertGoneToast = "Nothing was saved. " + AlertGone;

    /// <summary>One alert, with values no other control of its row shares, saved, as the only row of the definitions
    /// tab (the fixture of the UI-02 row facts).</summary>
    private static async Task<AlertDefinition> ShowOneRowAsync(Mounted m)
    {
        var alert = m.Definitions.GetAllAlerts()[0];
        alert.Enabled = true;
        alert.Severity = "Critical";
        alert.Thresholds.Warning = 4321;
        alert.Thresholds.Critical = 8765;
        alert.FrequencySeconds = 7770;
        alert.NextAlertDelayMinutes = 333;
        alert.SendEmail = true;
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateAlert(alert));

        await Change(m, () =>
        {
            PageField(m, "_allAlerts").SetValue(m.Page, new List<AlertDefinition> { alert });
            PageField(m, "_activeTab").SetValue(m.Page, "definitions");
        });
        return alert;
    }

    /// <summary>The store's file is written again WITHOUT the alert and the store reads it again, so the id is no
    /// longer in the store while the page still shows its row. PREMISE, measured in round A3-4: the product has no
    /// caller that reads the alert list again (AlertDefinitionService.Load runs from the constructor only), so the
    /// store's own Load is reached by reflection here.</summary>
    private static void ReloadTheStoreWithoutTheAlert(Mounted m, string alertId)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(m.DefinitionsPath))!;
        var alerts = root["alerts"]!.AsArray();
        for (var i = alerts.Count - 1; i >= 0; i--)
            if ((string?)alerts[i]?["id"] == alertId) alerts.RemoveAt(i);
        File.WriteAllText(m.DefinitionsPath, root.ToJsonString());

        var load = typeof(AlertDefinitionService).GetMethod("Load", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes);
        Assert.True(load != null, "fixture: AlertDefinitionService has no private Load()");
        load!.Invoke(m.Definitions, null);
        Assert.False(m.Definitions.IsStoreDamaged, "fixture: the definitions file written without the alert did not load");
        Assert.True(m.Definitions.GetAlert(alertId) == null && m.Definitions.GetAllAlerts().Count > 0,
            "fixture: the store read again still holds the alert, or holds no alert at all");
    }

    private static string ToastsOf(Mounted m)
    {
        lock (m.Toasts)
            return m.Toasts.Count == 0 ? "none" : string.Join(" | ", m.Toasts.Select(t => t.Type + ": " + t.Title + " " + t.Message));
    }

    /// <summary>
    /// R2-MUT-4, one fact per control of a definitions row: the six that save through
    /// AlertDefinitionService.UpdateAlert and the enabled box that saves through SetAlertEnabled. The alert is gone
    /// from the store (both writers answer NothingToWrite, which at their one site each means "this id is not in the
    /// store"). Required: an error that says ONLY "Nothing was saved. The alert is no longer in the definitions
    /// file. Reload the page." (ruling A3R4-MUT-2, round A3-5: no disk-full clause); the row's model holds the value it had; the batch sent to the browser
    /// carries the control's attribute with that value; the store still has no such alert. RED at 4973c107 by
    /// assertion on the toast, all seven rows (read, not run by the builder): the page took NothingToWrite for a save
    /// that landed, kept the new value in the row and said nothing.
    /// </summary>
    [Theory]
    [MemberData(nameof(RowControls))]
    public async Task A3_4_MUT4_a_row_control_says_the_alert_is_gone_and_is_not_shown_as_saved(
        int control, string label, object entered, string attribute, string onDisk)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var alert = await ShowOneRowAsync(m);
        ReloadTheStoreWithoutTheAlert(m, alert.Id);

        var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7,
            $"fixture: the definitions row has {handlers.Count} change handlers, not the 7 this fact knows (enabled, severity, warning, critical, frequency, next delay, send email)");
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

        // RE-KEYED in round A3-5 (ruling A3R4-MUT-2): the toast is ONLY "Nothing was saved. " + AlertGone. It was the
        // could-not-save sentence with AlertGone appended; no write was tried, so "disk full" is false there.
        bool said;
        lock (m.Toasts)
            said = m.Toasts.Any(t => t.Type == ToastType.Error
                                     && (t.Title + " " + t.Message).Contains(AlertGoneToast, StringComparison.Ordinal)
                                     && !(t.Title + " " + t.Message).Contains("disk full", StringComparison.Ordinal));
        Assert.True(said,
            $"R2-MUT-4: the {label} was changed for an alert that is no longer in the store, and the page did not say only "
            + $"\"{AlertGoneToast}\" (no disk-full clause: no write was tried). Toasts: {ToastsOf(m)}");
        Assert.True(onDisk == ModelValue(alert, control),
            $"R2-MUT-4: the {label} of an alert that is gone keeps the value that was never saved ({ModelValue(alert, control)}), not the value it had ({onDisk})");
        Assert.True(m.Renderer.SentAttributes.Contains((attribute, onDisk)),
            $"R2-MUT-4: nothing told the browser to show the {label} with the value it had ({attribute}=\"{onDisk}\"). Sent: " + Sent(m));
        Assert.Null(m.Definitions.GetAlert(alert.Id));
    }

    /// <summary>
    /// R2-MUT-4 at the Full Edit dialog (SaveEdit, the eighth caller of UpdateAlert on the page): the alert is gone
    /// from the store. Required: the error that says ONLY "Nothing was saved. The alert is no longer in the definitions
    /// file. Reload the page." (ruling A3R4-MUT-2, round A3-5), no
    /// "saved" message, and the editor stays open with the edit. RED at 4973c107 by assertion (read, not run by the
    /// builder): SaveEdit closed the editor under "Alert definition saved".
    /// </summary>
    [Fact]
    public async Task A3_4_MUT4_the_full_edit_says_the_alert_is_gone_and_stays_open()
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var alert = await ShowOneRowAsync(m);
        var edit = m.PageType.GetMethod("EditAlert", BindingFlags.Instance | BindingFlags.NonPublic);
        var saveEdit = m.PageType.GetMethod("SaveEdit", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(edit != null && saveEdit != null, "fixture: Pages/Alerts.razor has no EditAlert or no SaveEdit");

        ReloadTheStoreWithoutTheAlert(m, alert.Id);
        lock (m.Toasts) m.Toasts.Clear();
        await m.Renderer.Dispatcher.InvokeAsync(() =>
        {
            edit!.Invoke(m.Page, new object[] { alert });
            Assert.True(PageField(m, "_editingAlert").GetValue(m.Page) != null, "fixture: EditAlert did not open the editor");
            saveEdit!.Invoke(m.Page, null);
        });

        bool said, saved;
        lock (m.Toasts)
        {
            // RE-KEYED in round A3-5 (ruling A3R4-MUT-2): ONLY "Nothing was saved. " + AlertGone, no disk-full clause.
            said = m.Toasts.Any(t => t.Type == ToastType.Error
                                     && (t.Title + " " + t.Message).Contains(AlertGoneToast, StringComparison.Ordinal)
                                     && !(t.Title + " " + t.Message).Contains("disk full", StringComparison.Ordinal));
            saved = m.Toasts.Any(t => t.Type == ToastType.Success);
        }
        Assert.True(said && !saved,
            $"R2-MUT-4: Full Edit saved an alert that is no longer in the store and did not say only \"{AlertGoneToast}\" (no disk-full clause: no write was tried). Toasts: {ToastsOf(m)}");
        Assert.True(PageField(m, "_editingAlert").GetValue(m.Page) != null,
            "R2-MUT-4: Full Edit closed the editor though nothing was saved, so the edit is lost with no way to copy it");
        Assert.Null(m.Definitions.GetAlert(alert.Id));
    }

    /// <summary>
    /// R2-MUT-4 and A3R2-UI-3 (= R2-MUT-1), the call sites. The predicate and the wording are driven (BEHAVIOUR,
    /// reached by reflection: neither exists at 4973c107, so the fact is RED there by assertion). That each of the
    /// EIGHT handlers that save one alert tests its outcome through them is read from the page's TEXT: a TRIPWIRE,
    /// not a guarantee. A3R2-UI-3: SaveEdit is one of the eight; its body holds <c>SaveDidNotLand(</c> and never
    /// <c>== StoreWriteOutcome.WriteFailed</c> (that part alone is GREEN at 4973c107; its proof is the mutant).
    /// </summary>
    [Fact]
    public void A3_4_source_text_every_handler_that_saves_one_alert_tests_its_outcome_through_AlertSaveDidNotLand()
    {
        var pageType = Product.GetType(AlertsPage);
        if (pageType == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(AlertsPage, _out),
                AlertsPage + " is missing from the product assembly, and the community build is not what removes it (renamed, moved or deleted)");
            return;
        }

        const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var didNotLand = pageType.GetMethod("AlertSaveDidNotLand", statics);
        var wording = pageType.GetMethod("AlertSaveFailureText", statics);
        Assert.True(didNotLand != null && wording != null,
            "R2-MUT-4: Pages/Alerts.razor has no AlertSaveDidNotLand or no AlertSaveFailureText: the handlers that save one alert "
            + "do not share one test of the outcome that knows an alert can be gone from the store");
        bool For(StoreWriteOutcome outcome) => (bool)didNotLand!.Invoke(null, new object[] { outcome })!;
        string Says(StoreWriteOutcome outcome) => (string)wording!.Invoke(null, new object[] { "Could not save.", outcome })!;
        Assert.True(For(StoreWriteOutcome.NothingToWrite), "R2-MUT-4: a save that found no such alert in the store is taken for a save that landed");
        Assert.True(For(StoreWriteOutcome.WriteFailed));
        Assert.True(For(StoreWriteOutcome.RefusedStoreUnreadable));
        Assert.False(For(StoreWriteOutcome.Saved));
        Assert.Equal(AlertGoneToast, Says(StoreWriteOutcome.NothingToWrite));   // RE-KEYED in round A3-5 (ruling A3R4-MUT-2): the one sentence, whatever could-not-save text was passed
        Assert.Equal("Could not save.", Says(StoreWriteOutcome.WriteFailed));
        Assert.Equal("Could not save.", Says(StoreWriteOutcome.RefusedStoreUnreadable));

        var page = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Alerts.razor"));
        foreach (var handler in new[]
                 {
                     "private void OnSeverityChanged(", "private void OnWarningThresholdChanged(", "private void OnCriticalThresholdChanged(",
                     "private void OnFrequencySecondsChanged(", "private void OnNextAlertDelayChanged(", "private void OnSendEmailChanged(",
                     "private void ToggleAlert(", "private void SaveEdit(",
                 })
        {
            var body = Member(page, handler);
            Assert.True(body.Contains("SaveDidNotLand(", StringComparison.Ordinal),
                $"A3R2-UI-3: {handler}...) does not test its save through SaveDidNotLand, so a refused save is not handled as a failed one");
            Assert.True(body.Contains("if (AlertSaveDidNotLand(outcome))", StringComparison.Ordinal),
                $"R2-MUT-4: {handler}...) does not test its save through AlertSaveDidNotLand, so an alert that is gone from the store is shown as saved");
            Assert.True(body.Contains("AlertSaveFailureText(", StringComparison.Ordinal),
                $"R2-MUT-4: {handler}...) does not word its failure through AlertSaveFailureText, so it cannot say the alert is gone");
            Assert.DoesNotContain("== StoreWriteOutcome.WriteFailed", body, StringComparison.Ordinal);

            // Row A3-4-R3 (the round's continuation), the same TRIPWIRE: the six row handlers and ToggleAlert hand the
            // service ONE field by the alert's id, never write the row object, and take the row from the service
            // again. SaveEdit alone sends a whole definition (the Full Edit form).
            if (handler == "private void SaveEdit(")
            {
                Assert.True(body.Contains("Definitions.UpdateAlert(_editingAlert)", StringComparison.Ordinal),
                    "A3-4-R3: SaveEdit no longer sends the editor's definition through UpdateAlert; point this row at the save it makes");
                continue;
            }
            Assert.DoesNotContain("Definitions.UpdateAlert(", body, StringComparison.Ordinal);
            Assert.DoesNotContain("= previous", body, StringComparison.Ordinal);
            Assert.True(body.Contains("alert = RowNow(alert);", StringComparison.Ordinal),
                $"A3-4-R3: {handler}...) does not take its row from the service again after the save");
            if (handler == "private void ToggleAlert(")
            {
                Assert.True(body.Contains("Definitions.SetAlertEnabled(alert.Id, enabled)", StringComparison.Ordinal),
                    "A3-4-R3: ToggleAlert does not switch the alert by its id through SetAlertEnabled");
                Assert.DoesNotContain("alert.Enabled = ", body, StringComparison.Ordinal);
            }
            else
                Assert.True(Regex.Matches(body, Regex.Escape("Definitions.UpdateAlertField(alert.Id, a => a.")).Count == 1,
                    $"A3-4-R3: {handler}...) does not hand the service its ONE field by the alert's id (Definitions.UpdateAlertField(alert.Id, a => a.<field> = ...))");
        }
    }

    // ── Round A3-4, brief change A3-4-R2: the per-alert twin, MEASURED ────────────────────────────────────────

    /// <summary>ANOTHER HOLDER saves the alert's description after the page drew its row. <paramref name="replaced"/>:
    /// it saves a copy that REPLACES the stored definition, the way the Full Edit dialog does (EditAlert clones,
    /// SaveEdit sends the clone), so the page's row object is no longer the stored one. Otherwise it writes the
    /// stored object in place, the way a definitions row of another /alerts page does.</summary>
    private static void SecondHolderSavesTheDescription(Mounted m, string alertId, bool replaced, string description)
    {
        var live = m.Definitions.GetAlert(alertId);
        Assert.True(live != null, "fixture: the alert is not in the store");
        var next = replaced
            ? System.Text.Json.JsonSerializer.Deserialize<AlertDefinition>(System.Text.Json.JsonSerializer.Serialize(live))!
            : live!;
        next.Description = description;
        Assert.Equal(StoreWriteOutcome.Saved, m.Definitions.UpdateAlert(next));
    }

    /// <summary>
    /// A3-4-R2, shape 1, MEASURED per control of the definitions row (the six row handlers and ToggleAlert): another
    /// holder saved ANOTHER field of the same alert (its description), then this page's handler fails. Required: the
    /// store keeps the other holder's description, and the field the page tried to change is the stored value in the
    /// store and in the row. Each control is driven twice: with a second holder that wrote in place, and with one
    /// that replaced the stored definition (the row object is then detached). This is a MEASUREMENT of the twin and a
    /// REGRESSION GUARD: by reading, the base 4973c107 passes it (each handler puts back the value it read just
    /// before its own edit, and the store puts back the definition it held). Not a red-first row.
    /// </summary>
    [Theory]
    [MemberData(nameof(RowControls))]
    public async Task A3_4_R2_a_row_save_that_did_not_land_keeps_another_holders_save_of_the_same_alert(
        int control, string label, object entered, string attribute, string onDisk)
    {
        foreach (var replaced in new[] { false, true })
        {
            var holder = replaced ? "a holder that replaced the stored definition" : "a holder that wrote in place";
            var m = await MountAsync(AlertsPage, damaged: false);
            if (m == null) return;

            var row = await ShowOneRowAsync(m);
            SecondHolderSavesTheDescription(m, row.Id, replaced, "saved by the second holder");

            Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
            var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
            Assert.True(handlers.Count == 7, $"fixture: the definitions row has {handlers.Count} change handlers, not 7");
            m.Renderer.SentAttributes.Clear();
            lock (m.Toasts) m.Toasts.Clear();
            await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

            lock (m.Toasts) Assert.Contains(m.Toasts, t => t.Type == ToastType.Error);
            var stored = m.Definitions.GetAlert(row.Id);
            Assert.True(stored != null, $"A3-4-R2 ({holder}): the alert left the store");
            Assert.True(stored!.Description == "saved by the second holder",
                $"A3-4-R2 ({holder}): a failed save of the {label} lost another holder's saved description; the store holds \"{stored.Description}\"");
            Assert.True(onDisk == ModelValue(stored, control),
                $"A3-4-R2 ({holder}): after a failed save of the {label} the STORE holds {ModelValue(stored, control)}, not the stored value {onDisk}");
            Assert.True(onDisk == ModelValue(row, control),
                $"A3-4-R2 ({holder}): after a failed save of the {label} the row holds {ModelValue(row, control)}, not the stored value {onDisk}");
            Assert.True(m.Renderer.SentAttributes.Contains((attribute, onDisk)),
                $"A3-4-R2 ({holder}): nothing told the browser to show the {label} with the stored value ({attribute}=\"{onDisk}\"). Sent: " + Sent(m));
        }
    }

    /// <summary>
    /// A3-4-R2, shape 2 at ToggleAlert, MEASURED: another holder REPLACED the stored definition (a Full Edit that
    /// changed the description), so this page's row object is detached, and the page then switches the alert off and
    /// the save LANDS. Required: the store holds the other holder's description AND enabled off. REGRESSION GUARD: by
    /// reading, the base 4973c107 passes it, because SetAlertEnabled writes the STORED definition by id and never
    /// sends the row. Not a red-first row.
    /// <para>THE SAME SHAPE AT THE SIX ROW HANDLERS did not hold at the base: each sent its row object whole through
    /// UpdateAlert. It is the next fact, fixed in the round's continuation (row A3-4-R3).</para>
    /// </summary>
    [Fact]
    public async Task A3_4_R2_the_enabled_box_keeps_a_full_edit_another_holder_saved()
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var row = await ShowOneRowAsync(m);
        SecondHolderSavesTheDescription(m, row.Id, replaced: true, "saved by the second holder");
        Assert.False(ReferenceEquals(row, m.Definitions.GetAlert(row.Id)), "fixture: the row object is still the stored one, so the shape is not the detached one");

        var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7, $"fixture: the definitions row has {handlers.Count} change handlers, not 7");
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[0], new ChangeEventArgs { Value = false });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var stored = m.Definitions.GetAlert(row.Id);
        Assert.True(stored != null && stored.Description == "saved by the second holder" && !stored.Enabled,
            $"A3-4-R2: switching the alert off lost another holder's Full Edit or did not land: description \"{stored?.Description}\", enabled {stored?.Enabled}");
    }

    // ── Round A3-4, the continuation (row A3-4-R3): ONE field, on what the service holds now ──────────────────

    /// <summary>The one row the page shows (the fixture of <see cref="ShowOneRowAsync"/>), as the page holds it now.</summary>
    private static AlertDefinition PageRow(Mounted m) =>
        ((List<AlertDefinition>)PageField(m, "_allAlerts").GetValue(m.Page)!).Single();

    /// <summary>Every JSON-mapped value of an object, as text: two equal texts mean nothing of it was changed.</summary>
    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value, value.GetType());

    /// <summary>One alert as the FILE holds it now.</summary>
    private static System.Text.Json.JsonElement FileAlert(Mounted m, string alertId)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(m.DefinitionsPath));
        foreach (var alert in doc.RootElement.GetProperty("alerts").EnumerateArray())
            if (alert.GetProperty("id").GetString() == alertId) return alert.Clone();
        Assert.Fail($"fixture: the definitions file holds no alert {alertId}");
        return default;
    }

    /// <summary>
    /// A3-4-R2, shape 2 (fixed by row A3-4-R3): another holder REPLACED the stored definition after this page drew
    /// its row (a Full Edit that changed the description: EditAlert clones, SaveEdit sends the clone), so the row
    /// object is detached. The page then changes ONE field of the row and the save LANDS. Required: the store and the
    /// FILE hold the other holder's description AND the page's one edit, and the page's row is the service's
    /// definition (so it shows both). Control 0 is the enabled box (SetAlertEnabled); controls 1 to 6 are the six row
    /// handlers. RED at 4973c107 by assertion (read, not run by the builder): controls 1 to 6 sent the old row whole
    /// through UpdateAlert, so the description was lost; control 0 kept the description and fails on the page's row,
    /// which stayed the old object.
    /// </summary>
    [Theory]
    [InlineData(0, "enabled checkbox", false)]
    [InlineData(1, "severity select", "Warning")]
    [InlineData(2, "warning input", "1111")]
    [InlineData(3, "critical input", "2222")]
    [InlineData(4, "frequency input", "3330")]
    [InlineData(5, "next-delay input", "44")]
    [InlineData(6, "send-email checkbox", false)]
    public async Task A3_4_R2_a_row_save_that_lands_keeps_a_full_edit_another_holder_saved(int control, string label, object entered)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var row = await ShowOneRowAsync(m);
        SecondHolderSavesTheDescription(m, row.Id, replaced: true, "saved by the second holder");
        Assert.False(ReferenceEquals(row, m.Definitions.GetAlert(row.Id)), "fixture: the row object is still the stored one, so the shape is not the detached one");

        var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7, $"fixture: the definitions row has {handlers.Count} change handlers, not 7");
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var stored = m.Definitions.GetAlert(row.Id);
        Assert.True(stored != null, "A3-4-R2: the alert left the store");
        Assert.True(stored!.Description == "saved by the second holder",
            $"A3-4-R2 (lost update): a save of the {label} that landed wrote the page's old row over another holder's Full Edit; "
            + $"the store holds the description \"{stored.Description}\"");
        Assert.Equal(Convert.ToString(entered, CultureInfo.InvariantCulture), ModelValue(stored, control));
        Assert.True(FileAlert(m, row.Id).GetProperty("description").GetString() == "saved by the second holder",
            $"A3-4-R2 (lost update): after a save of the {label} the FILE no longer holds another holder's Full Edit");
        Assert.True(ReferenceEquals(PageRow(m), stored),
            $"A3-4-R3: after a save of the {label} that landed, the page's row is not the service's definition of the alert, "
            + "so the row does not show the Full Edit another holder saved");
    }

    /// <summary>
    /// Row A3-4-R3, the same shape when the page's save does NOT land: another holder REPLACED the stored definition
    /// (a Full Edit), then a control of the page's old row is changed and the write fails. Required: the failure
    /// toast; the store holds the other holder's description and the stored value of the control; the FILE is
    /// unchanged; the page's row IS the service's definition (so it shows the Full Edit), and the browser is sent the
    /// control with the stored value. RED at 4973c107 by assertion on the page's row, all seven controls (read, not
    /// run by the builder): the page kept its old row object.
    /// </summary>
    [Theory]
    [MemberData(nameof(RowControls))]
    public async Task A3_4_R3_a_row_save_that_did_not_land_shows_the_full_edit_another_holder_saved(
        int control, string label, object entered, string attribute, string onDisk)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var row = await ShowOneRowAsync(m);
        SecondHolderSavesTheDescription(m, row.Id, replaced: true, "saved by the second holder");
        var fileBefore = File.ReadAllText(m.DefinitionsPath);

        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7, $"fixture: the definitions row has {handlers.Count} change handlers, not 7");
        m.Renderer.SentAttributes.Clear();
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

        lock (m.Toasts) Assert.Contains(m.Toasts, t => t.Type == ToastType.Error);
        var stored = m.Definitions.GetAlert(row.Id);
        Assert.True(stored != null && stored.Description == "saved by the second holder" && onDisk == ModelValue(stored, control),
            $"A3-4-R3: a failed save of the {label} changed the store: description \"{stored?.Description}\", "
            + $"the {label} {(stored == null ? "(alert gone)" : ModelValue(stored, control))}, stored value {onDisk}");
        Assert.True(File.ReadAllText(m.DefinitionsPath) == fileBefore, $"A3-4-R3: a failed save of the {label} changed the definitions file");
        Assert.True(ReferenceEquals(PageRow(m), stored),
            $"A3-4-R3: after a failed save of the {label} the page's row is not the service's definition of the alert, "
            + "so the row does not show the Full Edit another holder saved");
        Assert.True(m.Renderer.SentAttributes.Contains((attribute, onDisk)),
            $"A3-4-R3: nothing told the browser to show the {label} with the stored value ({attribute}=\"{onDisk}\"). Sent: " + Sent(m));
    }

    /// <summary>
    /// Row A3-4-R3, "no caller mutates a service object", at the seven controls of a definitions row: the fact holds
    /// the object the service returned BEFORE the save and requires every JSON-mapped value of it to be unchanged
    /// after a save that did not land AND after one that landed; the new value is in the store, in a new object.
    /// RED at 4973c107 by assertion on the landed save, all seven controls (read, not run by the builder): the six
    /// row handlers wrote the row object, which was the service's own, and SetAlertEnabled wrote the stored object.
    /// The failed-save half alone is a REGRESSION GUARD (the base put the value back).
    /// </summary>
    [Theory]
    [MemberData(nameof(RowControls))]
    public async Task A3_4_R3_no_row_control_changes_the_object_the_service_held(
        int control, string label, object entered, string attribute, string onDisk)
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var held = await ShowOneRowAsync(m);
        Assert.True(ReferenceEquals(held, m.Definitions.GetAlert(held.Id)), "fixture: the row is not the object the service holds");
        var before = Json(held);

        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        var handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7, $"fixture: the definitions row has {handlers.Count} change handlers, not 7");
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });
        Assert.True(Json(held) == before,
            $"A3-4-R3: a save of the {label} that did not land changed the object the service held before it ({attribute})");
        Assert.True(onDisk == ModelValue(m.Definitions.GetAlert(held.Id)!, control),
            $"A3-4-R3: a save of the {label} that did not land changed the store");

        Directory.Delete(m.DefinitionsPath + ".tmp");
        handlers = m.Renderer.ChangeHandlersInTableBody(m.PageId);
        Assert.True(handlers.Count == 7, "fixture: the row redrawn after the failed save lost a change handler");
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handlers[control], new ChangeEventArgs { Value = entered });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var stored = m.Definitions.GetAlert(held.Id)!;
        Assert.True(Json(held) == before,
            $"A3-4-R3: a save of the {label} that landed wrote the object the service held before it. A page hands the "
            + "service ONE field by the alert's id; it never changes an AlertDefinition object.");
        Assert.False(ReferenceEquals(held, stored), $"A3-4-R3: after a save of the {label} the service still holds the same object, so the edit was made in place");
        Assert.Equal(Convert.ToString(entered, CultureInfo.InvariantCulture), ModelValue(stored, control));
    }

    /// <summary>
    /// Row A3-4-R3 at the Full Edit form: another holder's Full Edit REPLACED the stored definition, and this page
    /// then opens Full Edit from its OLD row. Required: the editor shows the other holder's description (it is a copy
    /// of what the service holds now, and not the service's own object), and saving the form keeps it. RED at
    /// 4973c107 by assertion (read, not run by the builder): EditAlert cloned the row, so the form showed the old
    /// description and SaveEdit wrote it back over the other holder's.
    /// </summary>
    [Fact]
    public async Task A3_4_R3_full_edit_opens_on_what_the_service_holds_now()
    {
        var m = await MountAsync(AlertsPage, damaged: false);
        if (m == null) return;

        var row = await ShowOneRowAsync(m);
        SecondHolderSavesTheDescription(m, row.Id, replaced: true, "saved by the second holder");
        var edit = m.PageType.GetMethod("EditAlert", BindingFlags.Instance | BindingFlags.NonPublic);
        var saveEdit = m.PageType.GetMethod("SaveEdit", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(edit != null && saveEdit != null, "fixture: Pages/Alerts.razor has no EditAlert or no SaveEdit");

        await m.Renderer.Dispatcher.InvokeAsync(() => { edit!.Invoke(m.Page, new object[] { row }); });
        var editing = (AlertDefinition?)PageField(m, "_editingAlert").GetValue(m.Page);
        Assert.True(editing != null, "fixture: EditAlert did not open the editor");
        Assert.True(editing!.Description == "saved by the second holder",
            $"A3-4-R3: Full Edit opened from an old row shows the description \"{editing.Description}\", not the one another holder saved. "
            + "Saving the form would write the old values back.");
        Assert.False(ReferenceEquals(editing, m.Definitions.GetAlert(row.Id)), "A3-4-R3: the editor holds the service's own object, so typing in the form changes the running service");

        lock (m.Toasts) m.Toasts.Clear();
        await m.Renderer.Dispatcher.InvokeAsync(() => { saveEdit!.Invoke(m.Page, null); });
        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        Assert.True(m.Definitions.GetAlert(row.Id)?.Description == "saved by the second holder",
            "A3-4-R3: saving the Full Edit form opened from an old row lost the description another holder saved");
    }

    /// <summary>
    /// Row A3-4-R3, "no caller mutates a service object", at the Global Settings grid (one checkbox through
    /// SaveNotificationDefault, one number input through SaveGlobalDefaults): the object the service returned before
    /// the save is unchanged after a save that did not land AND after one that landed; the new value is in the
    /// service, in a new object. RED at 4973c107 by assertion on the landed save (read, not run by the builder): the
    /// page held the service's own object and wrote it.
    /// </summary>
    [Theory]
    [InlineData("checkbox")]
    [InlineData("number")]
    public async Task A3_4_R3_no_global_settings_input_changes_the_object_the_service_held(string input)
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;

        var held = m.Definitions.GetGlobalDefaults();
        var before = Json(held);

        Directory.CreateDirectory(m.DefinitionsPath + ".tmp");
        await Dispatch(m, GlobalInputHandler(m, input, quietShowsTicked: true), new ChangeEventArgs { Value = GlobalInputEntry(input) });
        Assert.True(Json(held) == before, $"A3-4-R3: a save of the {input} that did not land changed the object the service held before it");
        Assert.True(ReferenceEquals(held, m.Definitions.GetGlobalDefaults()), "A3-4-R3: after a save that did not land the service does not hold its previous object");

        Directory.Delete(m.DefinitionsPath + ".tmp");
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, GlobalInputHandler(m, input, quietShowsTicked: true), new ChangeEventArgs { Value = GlobalInputEntry(input) });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var now = m.Definitions.GetGlobalDefaults();
        Assert.True(Json(held) == before,
            $"A3-4-R3: a save of the {input} that landed wrote the object the service held before it. The page hands the "
            + "service ONE field; it never changes the service's settings object.");
        Assert.False(ReferenceEquals(held, now), "A3-4-R3: after the save the service still holds the same object, so the edit was made in place");
        Assert.True(input == "checkbox" ? now.QuietCauseAlerts == false : now.RetentionDays == 600, "fixture: the save that landed did not store its value");
    }

    /// <summary>
    /// Row A3-4-R3, the shape row "B replaces the global object (AlertNotificationDefaults.Decide); A saves
    /// CooldownMinutes and lands": the page loaded, the banner's decision (Decline: quiet cause alerts off, email
    /// off) was then saved by another holder through the product's own helper, and the page saves the reminder
    /// period. Required: the service and the file hold the decision AND the reminder. RED at 4973c107 by assertion
    /// (read, not run by the builder): the page sent its old object whole and wrote quiet cause alerts back on.
    /// </summary>
    [Fact]
    public async Task A3_4_R3_a_reminder_save_keeps_the_banner_decision_another_holder_saved()
    {
        var m = await MountGlobalSettingsAsync();
        if (m == null) return;

        var (decided, refusal) = AlertNotificationDefaults.Decide(m.Definitions, null, accept: false, changedBy: "second holder");
        Assert.True(decided == StoreWriteOutcome.Saved && refusal == null, $"fixture: the banner decision was not saved ({decided}, {refusal})");

        var handler = GlobalSettingHandler(m, 0);
        lock (m.Toasts) m.Toasts.Clear();
        await Dispatch(m, handler, new ChangeEventArgs { Value = "999" });

        lock (m.Toasts) Assert.DoesNotContain(m.Toasts, t => t.Type == ToastType.Error);
        var held = m.Definitions.GetGlobalDefaults();
        var file = FileGlobalDefaults(m);
        Assert.True(held.QuietCauseAlerts == false && held.EmailNotifyingAlerts == false && !file.GetProperty("quietCauseAlerts").GetBoolean(),
            $"A3-4-R3 (lost update): a save of the reminder on /alerts wrote the page's old settings over the banner decision another holder saved: "
            + $"quiet cause alerts {held.QuietCauseAlerts}, email {held.EmailNotifyingAlerts}");
        Assert.True(held.CooldownMinutes == 999 && file.GetProperty("cooldownMinutes").GetInt32() == 999,
            $"A3-4-R3: the page's own edit (reminder 999) did not land: service {held.CooldownMinutes}");
        Assert.True(held.AutoAcknowledgeHours == 67 && held.RetentionDays == 456 && !held.Enabled,
            "A3-4-R3: a save of the reminder changed another field of the global settings");
    }

    // ── Row A3-4-R3 at /check-validator: the query save of the edit dialog (EditAlertRow) ─────────────────────

    private sealed class ValidatorRow
    {
        public Mounted M = null!;
        public object Row = null!;
        public AlertDefinition Alert = null!;
    }

    /// <summary>/check-validator over a loaded store, with the edit dialog opened (EditAlertRow) on the first alert
    /// row that offers Save to Config (a routed alert offers none). The row type is a nested class of a component
    /// that not every build profile holds, so it is read by reflection.</summary>
    private async Task<ValidatorRow?> OpenValidatorRowAsync()
    {
        var m = await MountAsync(ValidatorPage, damaged: false);
        if (m == null) return null;

        var editRow = m.PageType.GetMethod("EditAlertRow", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(editRow != null, "fixture: Pages/CheckValidator.razor has no EditAlertRow");
        var rows = ((System.Collections.IEnumerable)PageField(m, "_alertRows").GetValue(m.Page)!).Cast<object>().ToList();
        foreach (var row in rows)
        {
            var alert = (AlertDefinition?)row.GetType().GetProperty("AlertDef")!.GetValue(row);
            if (alert == null) continue;
            await m.Renderer.Dispatcher.InvokeAsync(() => { editRow!.Invoke(m.Page, new[] { row }); });
            if (PageField(m, "_modalSaveAction").GetValue(m.Page) != null)
                return new ValidatorRow { M = m, Row = row, Alert = alert };
        }
        Assert.Fail($"fixture: none of the {rows.Count} alert rows of /check-validator offers Save to Config");
        return null;
    }

    private static AlertDefinition? ValidatorRowAlert(ValidatorRow v) =>
        (AlertDefinition?)v.Row.GetType().GetProperty("AlertDef")!.GetValue(v.Row);

    /// <summary>Types a query into the open dialog and presses Save to Config (the dialog's save action).</summary>
    private static async Task SaveValidatorQueryAsync(ValidatorRow v, string query)
    {
        PageField(v.M, "_modalQuery").SetValue(v.M.Page, query);
        var save = (Action?)PageField(v.M, "_modalSaveAction").GetValue(v.M.Page);
        Assert.True(save != null, "fixture: the dialog has no save action");
        await v.M.Renderer.Dispatcher.InvokeAsync(() => { save!(); });
        v.M.Renderer.RethrowErrors();
    }

    private const string ValidatorQuery = "SELECT 42 AS a3_4_r3_query";

    /// <summary>
    /// Row A3-4-R3, the shape row "CheckValidator: B Full-Edits X; the validator saves X's query and lands". Required:
    /// no error, the store holds the other holder's description AND the new query, and the validator's row holds the
    /// service's definition. RED at 4973c107 by assertion (read, not run by the builder): the validator sent its old
    /// row object whole through UpdateAlert, so the description was lost.
    /// </summary>
    [Fact]
    public async Task A3_4_R3_the_check_validator_query_save_keeps_a_full_edit_another_holder_saved()
    {
        var v = await OpenValidatorRowAsync();
        if (v == null) return;

        SecondHolderSavesTheDescription(v.M, v.Alert.Id, replaced: true, "saved by the second holder");
        lock (v.M.Toasts) v.M.Toasts.Clear();
        await SaveValidatorQueryAsync(v, ValidatorQuery);

        lock (v.M.Toasts) Assert.DoesNotContain(v.M.Toasts, t => t.Type == ToastType.Error);
        lock (v.M.Toasts) Assert.Contains(v.M.Toasts, t => t.Type == ToastType.Success);
        var stored = v.M.Definitions.GetAlert(v.Alert.Id);
        Assert.True(stored != null && stored.Description == "saved by the second holder",
            $"A3-4-R3 (lost update): the Check Validator's query save wrote its old row over another holder's Full Edit; the store holds the description \"{stored?.Description}\"");
        Assert.True(stored!.Query == ValidatorQuery, "A3-4-R3: the Check Validator's query did not land in the store");
        Assert.True(FileAlert(v.M, v.Alert.Id).GetProperty("description").GetString() == "saved by the second holder"
                    && FileAlert(v.M, v.Alert.Id).GetProperty("query").GetString() == ValidatorQuery,
            "A3-4-R3: the FILE does not hold the other holder's Full Edit plus the new query");
        Assert.True(ReferenceEquals(ValidatorRowAlert(v), stored), "A3-4-R3: after the save the validator's row does not hold the service's definition of the alert");
    }

    /// <summary>
    /// Row A3-4-R3, the shape row "X not in the store" at CheckValidator EditAlertRow: the alert is gone from the
    /// store (AlertDefinitionService.UpdateAlertField answers NothingToWrite). Required: ONLY "Nothing was saved. The
    /// alert is no longer in the definitions file. Reload the page." (ruling A3R4-MUT-2, round A3-5: no disk-full
    /// clause), no "Saved" message, and nothing changed.
    /// RED at 4973c107 by assertion (read, not run by the builder): the validator took NothingToWrite for a save that
    /// landed and said "Saved query".
    /// </summary>
    [Fact]
    public async Task A3_4_R3_the_check_validator_says_the_alert_is_gone_and_is_not_shown_as_saved()
    {
        var v = await OpenValidatorRowAsync();
        if (v == null) return;

        var queryBefore = v.Alert.Query;
        ReloadTheStoreWithoutTheAlert(v.M, v.Alert.Id);
        lock (v.M.Toasts) v.M.Toasts.Clear();
        await SaveValidatorQueryAsync(v, ValidatorQuery);

        bool said, saved;
        lock (v.M.Toasts)
        {
            // RE-KEYED in round A3-5 (ruling A3R4-MUT-2): ONLY "Nothing was saved. " + AlertGone, no disk-full clause,
            // though the validator passes its own could-not-save sentence to the one wording.
            said = v.M.Toasts.Any(t => t.Type == ToastType.Error
                                       && (t.Title + " " + t.Message).Contains(AlertGoneToast, StringComparison.Ordinal)
                                       && !(t.Title + " " + t.Message).Contains("disk full", StringComparison.Ordinal));
            saved = v.M.Toasts.Any(t => t.Type == ToastType.Success);
        }
        Assert.True(said && !saved,
            $"A3-4-R3: the Check Validator saved the query of an alert that is no longer in the store and did not say only \"{AlertGoneToast}\" (no disk-full clause: no write was tried). Toasts: {ToastsOf(v.M)}");
        Assert.True(v.Alert.Query == queryBefore, "A3-4-R3: the query of an alert that is gone was changed in the row's definition though nothing was saved");
        Assert.Null(v.M.Definitions.GetAlert(v.Alert.Id));
    }

    /// <summary>
    /// Row A3-4-R3, "no caller mutates a service object", at CheckValidator EditAlertRow: the object the service
    /// returned before the save is unchanged after a save that did not land (the failure is said, the store and the
    /// file keep the query) AND after one that landed (the new query is in the store, in a new object). RED at
    /// 4973c107 by assertion on the landed save (read, not run by the builder): the validator wrote the query into
    /// the service's own object. The failed-save half alone is a REGRESSION GUARD.
    /// </summary>
    [Fact]
    public async Task A3_4_R3_the_check_validator_never_changes_the_object_the_service_held()
    {
        var v = await OpenValidatorRowAsync();
        if (v == null) return;

        var held = v.Alert;
        Assert.True(ReferenceEquals(held, v.M.Definitions.GetAlert(held.Id)), "fixture: the validator's row does not hold the object the service holds");
        var before = Json(held);
        var fileBefore = File.ReadAllText(v.M.DefinitionsPath);

        Directory.CreateDirectory(v.M.DefinitionsPath + ".tmp");
        lock (v.M.Toasts) v.M.Toasts.Clear();
        await SaveValidatorQueryAsync(v, ValidatorQuery);
        lock (v.M.Toasts)
            Assert.Contains(v.M.Toasts, t => t.Type == ToastType.Error && (t.Title + " " + t.Message).Contains("Nothing was saved", StringComparison.Ordinal));
        Assert.True(Json(held) == before, "A3-4-R3: a query save that did not land changed the object the service held before it");
        Assert.True(ReferenceEquals(held, v.M.Definitions.GetAlert(held.Id)) && File.ReadAllText(v.M.DefinitionsPath) == fileBefore,
            "A3-4-R3: a query save that did not land changed the store or the file");

        Directory.Delete(v.M.DefinitionsPath + ".tmp");
        lock (v.M.Toasts) v.M.Toasts.Clear();
        await SaveValidatorQueryAsync(v, ValidatorQuery);
        lock (v.M.Toasts) Assert.DoesNotContain(v.M.Toasts, t => t.Type == ToastType.Error);
        var stored = v.M.Definitions.GetAlert(held.Id)!;
        Assert.True(Json(held) == before,
            "A3-4-R3: a query save that landed wrote the object the service held before it. The validator hands the service "
            + "the query by the alert's id; it never changes an AlertDefinition object.");
        Assert.True(!ReferenceEquals(held, stored) && stored.Query == ValidatorQuery, "A3-4-R3: the query did not land in the store in a new object");
    }

    // ── the renderer ──────────────────────────────────────────────────────────────────────────────────────────

    private sealed class RootHost : IComponent
    {
        private readonly Type _type;
        private RenderHandle _handle;
        public int Id;
        public RootHost(Type type) => _type = type;
        public void Attach(RenderHandle renderHandle) => _handle = renderHandle;
        public Task SetParametersAsync(ParameterView parameters)
        {
            _handle.Render(b => { b.OpenComponent(0, _type); b.CloseComponent(); });
            return Task.CompletedTask;
        }
    }

    /// <summary>A renderer that keeps what each batch SENDS: the attribute frames among the batch's reference frames
    /// are the attributes the browser is told to set or to build an element with. An attribute whose value did not
    /// change since the last render is in no batch.</summary>
    private sealed class BatchRenderer : Renderer
    {
        public BatchRenderer(IServiceProvider sp, ILoggerFactory lf) : base(sp, lf) { }
        public override Dispatcher Dispatcher { get; } = Microsoft.AspNetCore.Components.Dispatcher.CreateDefault();
        public List<Exception> Errors { get; } = new();
        public List<(string Name, string Value)> SentAttributes { get; } = new();

        protected override void HandleException(Exception exception) => Errors.Add(exception);

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            var frames = renderBatch.ReferenceFrames;
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Attribute || frame.AttributeEventHandlerId != 0) continue;
                SentAttributes.Add((frame.AttributeName, Convert.ToString(frame.AttributeValue, CultureInfo.InvariantCulture) ?? ""));
            }
            return Task.CompletedTask;
        }

        public void RethrowErrors()
        {
            if (Errors.Count > 0)
                throw new InvalidOperationException("Page render threw: " + Errors[0], Errors[0]);
        }

        public Task MountAsync(RootHost host)
        {
            host.Id = AssignRootComponentId(host);
            return RenderRootComponentAsync(host.Id);
        }

        public (int Id, IComponent Component) ChildOf(int parentId, Type type)
        {
            var frames = GetCurrentRenderTreeFrames(parentId);
            for (var i = 0; i < frames.Count; i++)
                if (frames.Array[i].FrameType == RenderTreeFrameType.Component && frames.Array[i].ComponentType == type)
                    return (frames.Array[i].ComponentId, frames.Array[i].Component);
            throw new InvalidOperationException("The host did not render " + type.Name);
        }

        /// <summary>The text and markup the component draws now (its own frames, in order; not its child components).</summary>
        public string TextOf(int componentId)
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            var text = new StringBuilder();
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType == RenderTreeFrameType.Text) text.Append(frame.TextContent);
                else if (frame.FrameType == RenderTreeFrameType.Markup) text.Append(frame.MarkupContent);
            }
            return text.ToString();
        }

        /// <summary>Every input the component draws now that has an onchange handler, in the order drawn: its plain
        /// attributes and the handler's id.</summary>
        public List<(Dictionary<string, string> Attributes, ulong OnChange)> InputsWithChangeHandler(int componentId)
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            var found = new List<(Dictionary<string, string> Attributes, ulong OnChange)>();
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "input") continue;

                var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
                ulong handler = 0;
                var end = i + frame.ElementSubtreeLength;
                for (var j = i + 1; j < end && j < frames.Count; j++)
                {
                    var inner = frames.Array[j];
                    if (inner.FrameType != RenderTreeFrameType.Attribute) break;
                    if (inner.AttributeEventHandlerId == 0)
                        attributes[inner.AttributeName] = Convert.ToString(inner.AttributeValue, CultureInfo.InvariantCulture) ?? "";
                    else if (inner.AttributeName == "onchange")
                        handler = inner.AttributeEventHandlerId;
                }
                if (handler != 0) found.Add((attributes, handler));
            }
            return found;
        }

        /// <summary>The ids of the onchange handlers inside the component's table bodies, in the order drawn.</summary>
        public List<ulong> ChangeHandlersInTableBody(int componentId)
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            var ids = new List<ulong>();
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "tbody") continue;

                var end = i + frame.ElementSubtreeLength;
                for (var j = i + 1; j < end && j < frames.Count; j++)
                {
                    var inner = frames.Array[j];
                    if (inner.FrameType == RenderTreeFrameType.Attribute && inner.AttributeEventHandlerId != 0 && inner.AttributeName == "onchange")
                        ids.Add(inner.AttributeEventHandlerId);
                }
                i = end - 1;
            }
            return ids;
        }
    }

    private sealed class NoJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new NotSupportedException($"JS interop not available ({identifier}).");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new NotSupportedException($"JS interop not available ({identifier}).");
    }
}
