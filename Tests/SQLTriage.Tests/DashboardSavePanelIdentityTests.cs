/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT I-6 (lane small-followups-0924, NEW-dash-save-dup-id): every layout edit on a dashboard
    /// acts on the panel OBJECT the operator picked, never on "the first panel with that id". Two ends:
    /// the editor (<see cref="PanelEditorModal"/>) clones per panel object, and the save
    /// (<c>DynamicDashboard.DashSavePanel</c>) puts the clone in the slot of the panel that was opened.
    ///
    /// <para>Driven in sequence, editor then dashboard, off-renderer (there is no bUnit here): the real
    /// component methods through reflection, the real <see cref="AppUserState"/> on a loopback circuit,
    /// and a real file-backed <see cref="DashboardConfigService"/> in a temp folder. A test that calls
    /// DashSavePanel alone passes against the aliasing defect, because the alias lives in the editor.</para>
    ///
    /// <para>Also the PREMISE control for the SMALL-D6 = B migrator step (VS1): the query cache serves the
    /// LAST copy of a repeated id, a disabled copy included.</para>
    /// </summary>
    public class DashboardSavePanelIdentityTests : IDisposable
    {
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private readonly ITestOutputHelper _out;
        private readonly string _dir;

        public DashboardSavePanelIdentityTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "dash-save-identity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
        }

        // ── VS1: the premise the D6 = B migrator step rests on ─────────────────────────────────

        [Fact]
        public void Premise_VS1_the_query_cache_serves_the_last_copy_of_a_repeated_id_even_a_disabled_one()
        {
            var dashboard = new DashboardDefinition
            {
                Id = "repository",
                Panels =
                {
                    new PanelDefinition { Id = "repo.dup", Title = "enabled copy", Enabled = true, Query = { SqlServer = "SELECT 1 AS enabled_copy" } },
                    new PanelDefinition { Id = "repo.dup", Title = "disabled copy", Enabled = false, Query = { SqlServer = "SELECT 2 AS disabled_copy" } },
                },
            };
            var config = new DashboardConfigRoot { Dashboards = { dashboard } };
            var repeat = Assert.Single(DashboardPanelIds.FindRepeatedIds(config));
            Assert.Equal(new[] { 0, 1 }, repeat.Sites.Select(s => s.Index));

            var service = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, config);
            var served = service.GetQuery("repo.dup", "SqlServer");

            _out.WriteLine($"VS1: GetQuery(\"repo.dup\") with the enabled copy first and the disabled copy last served: {served}");
            Assert.Equal("SELECT 2 AS disabled_copy", served);
        }

        // ── I-6: the editor and the save, together ─────────────────────────────────────────────

        [Fact]
        public async Task Editing_the_second_copy_of_a_shared_id_changes_that_copy_and_not_the_first()
        {
            var (dash, dashboard, modal, path) = await NewEditorPairAsync(("repo.dup", "copy one"), ("repo.dup", "copy two"));

            // Premise: the fixture really repeats an id inside one dashboard (the crossdash walk, R5).
            var repeat = Assert.Single(DashboardPanelIds.FindRepeatedIds(new DashboardConfigRoot { Dashboards = { dashboard } }));
            Assert.Equal(new[] { 0, 1 }, repeat.Sites.Select(s => s.Index));

            Open(dash, modal, dashboard.Panels[0]);
            Assert.Equal("copy one", Working(modal).Title);
            Working(modal).Title = "copy one, edited";
            await SaveAsync(dash, modal);

            Open(dash, modal, dashboard.Panels[1]);
            Assert.Equal("copy two", Working(modal).Title);   // the editor shows copy 2, not copy 1's saved clone
            Working(modal).Title = "copy two, edited";
            await SaveAsync(dash, modal);

            _out.WriteLine($"slot 0 '{dashboard.Panels[0].Title}', slot 1 '{dashboard.Panels[1].Title}', same object {ReferenceEquals(dashboard.Panels[0], dashboard.Panels[1])}");
            Assert.Equal("copy one, edited", dashboard.Panels[0].Title);
            Assert.Equal("copy two, edited", dashboard.Panels[1].Title);
            Assert.False(ReferenceEquals(dashboard.Panels[0], dashboard.Panels[1]));
            Assert.Null(Get(dash, "_dashEditingPanel"));

            // And the file the save wrote says the same.
            Assert.Equal(new[] { "copy one, edited", "copy two, edited" }, SavedTitles(path, "d1"));
        }

        [Fact]
        public async Task Cancelling_an_edit_after_a_save_leaves_the_saved_panel_as_it_was()
        {
            var (dash, dashboard, modal, _) = await NewEditorPairAsync(("x.panel", "title x"));

            Open(dash, modal, dashboard.Panels[0]);
            Working(modal).Title = "saved title";
            await SaveAsync(dash, modal);

            Open(dash, modal, dashboard.Panels[0]);
            Assert.False(ReferenceEquals(Working(modal), dashboard.Panels[0]),
                "the editor is editing the stored panel itself, so Cancel cannot undo what is typed");
            Working(modal).Title = "typed, then cancelled";
            await CancelAsync(dash, modal);

            Assert.Equal("saved title", dashboard.Panels[0].Title);
        }

        [Fact]
        public async Task The_editor_reclones_when_the_opened_panel_changes_to_another_with_the_same_id()
        {
            var (dash, dashboard, modal, _) = await NewEditorPairAsync(("repo.dup", "copy one"), ("repo.dup", "copy two"));

            Open(dash, modal, dashboard.Panels[0]);
            Assert.Equal("copy one", Working(modal).Title);

            // The Panel parameter moves to the other copy while the editor is still open. An id test
            // cannot see the change; a reference test can.
            Open(dash, modal, dashboard.Panels[1]);
            Assert.Equal("copy two", Working(modal).Title);
        }

        // ── Fix round 1 (G1/V1): the dashboard changed while the editor was open ───────────────
        //
        // A write to dashboard-config.json (another tab's layout edit, a Settings restore) fires the file
        // watcher: DashboardConfigService.OnJsonFileChanged runs Load, then NotifyChanged, and
        // DynamicDashboard.OnConfigChanged re-points Dashboard at FRESH objects. The panel the editor opened
        // is then on no dashboard, so a save by reference alone found nothing and dropped the edit.

        [Fact]
        public async Task A_reload_during_an_edit_stores_the_edit_in_the_one_panel_with_that_id()
        {
            var (dash, dashboard, modal, path) = await NewEditorPairAsync(("x.panel", "title x"), ("y.panel", "title y"));

            Open(dash, modal, dashboard.Panels[1]);
            Working(modal).Title = "title y, edited";
            var fresh = Reload(dash);
            Assert.False(ReferenceEquals(dashboard.Panels[1], fresh.Panels[1]), "the reload must hand the dashboard fresh panel objects, or this test proves nothing");

            await SaveAsync(dash, modal);

            _out.WriteLine($"after the reload: slot 0 '{fresh.Panels[0].Title}', slot 1 '{fresh.Panels[1].Title}', notice: {Notice(dash) ?? "(none)"}");
            Assert.Equal("title y, edited", fresh.Panels[1].Title);
            Assert.Equal("title x", fresh.Panels[0].Title);
            Assert.Same(fresh, Get(dash, "Dashboard"));
            Assert.Null(Get(dash, "_dashEditingPanel"));
            Assert.Null(Notice(dash));
            Assert.Equal(new[] { "title x", "title y, edited" }, SavedTitles(path, "d1"));
        }

        [Fact]
        public async Task A_reload_during_an_edit_that_leaves_two_panels_with_the_id_refuses_the_save_and_keeps_the_editor_open()
        {
            var (dash, dashboard, modal, path) = await NewEditorPairAsync(("repo.dup", "copy one"), ("repo.dup", "copy two"));

            Open(dash, modal, dashboard.Panels[0]);
            Working(modal).Title = "copy one, edited";
            var fresh = Reload(dash);
            var repeat = Assert.Single(DashboardPanelIds.FindRepeatedIds(new DashboardConfigRoot { Dashboards = { fresh } }));
            Assert.Equal(new[] { 0, 1 }, repeat.Sites.Select(s => s.Index));
            var fileBefore = File.ReadAllBytes(path);

            await SaveAsync(dash, modal);

            AssertRefusedWithEditorOpen(dash, modal, path, fileBefore, "copy one, edited");
            Assert.Equal(new[] { "copy one", "copy two" }, fresh.Panels.Select(p => p.Title));
        }

        [Fact]
        public async Task A_reload_during_an_edit_that_removed_the_panel_refuses_the_save_and_keeps_the_editor_open()
        {
            var (dash, dashboard, modal, path) = await NewEditorPairAsync(("x.panel", "title x"), ("y.panel", "title y"));

            Open(dash, modal, dashboard.Panels[1]);
            Working(modal).Title = "title y, edited";

            // Another writer removes y.panel from the file, then the watcher reloads it.
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var panels = root["dashboards"]!.AsArray().Single(d => (string?)d!["id"] == "d1")!["panels"]!.AsArray();
            panels.RemoveAt(1);
            File.WriteAllText(path, root.ToJsonString());
            var fresh = Reload(dash);
            Assert.Equal(new[] { "x.panel" }, fresh.Panels.Select(p => p.Id));
            var fileBefore = File.ReadAllBytes(path);

            await SaveAsync(dash, modal);

            AssertRefusedWithEditorOpen(dash, modal, path, fileBefore, "title y, edited");
            Assert.Equal(new[] { "title x" }, fresh.Panels.Select(p => p.Title));
        }

        /// <summary>VISIBLY REFUSED with the editor left open: nothing written, the editor still showing what the
        /// operator typed, and the dashboard's layout notice saying the panel was not saved.</summary>
        private void AssertRefusedWithEditorOpen(DynamicDashboard dash, PanelEditorModal modal, string path, byte[] fileBefore, string typedTitle)
        {
            var notice = Notice(dash);
            _out.WriteLine($"notice: {notice ?? "(none)"}; editor open: {Get(dash, "_dashEditingPanel") != null}");
            Assert.Equal(fileBefore, File.ReadAllBytes(path));
            Assert.NotNull(Get(dash, "_dashEditingPanel"));
            Assert.True((bool)GetProperty(modal, "IsVisible")!, "the editor closed as though it had saved");
            Assert.Equal(typedTitle, Working(modal).Title);
            Assert.NotNull(notice);
            Assert.Contains("changed while you were editing", notice!, StringComparison.Ordinal);
            Assert.Contains("not saved", notice!, StringComparison.Ordinal);
        }

        /// <summary>What a write to dashboard-config.json does to an open dashboard: the service's Load (what
        /// OnJsonFileChanged runs), then the first line of DynamicDashboard.OnConfigChanged. OnConfigChanged
        /// itself is not called: it goes on to StartLoad, which needs a renderer.</summary>
        private static DashboardDefinition Reload(DynamicDashboard dash)
        {
            var service = Assert.IsType<DashboardConfigService>(GetProperty(dash, "ConfigService"));
            Invoke(service, "Load");
            var fresh = service.Config.Dashboards.Single(d => string.Equals(d.Id, "d1", StringComparison.OrdinalIgnoreCase));
            Set(dash, "Dashboard", fresh);
            return fresh;
        }

        private static string? Notice(DynamicDashboard dash) => (string?)GetProperty(dash, "LayoutRefusalNotice");

        // ── Driving the two components off-renderer ────────────────────────────────────────────

        private async Task<(DynamicDashboard Dash, DashboardDefinition Dashboard, PanelEditorModal Modal, string Path)>
            NewEditorPairAsync(params (string Id, string Title)[] panels)
        {
            // Every copy ENABLED: the config service's constructor runs the migrator, and SMALL-D6 = B
            // removes a DISABLED copy of an enabled panel's id at startup.
            var configPath = Path.Combine(_dir, "dashboard-config.json");
            var panelJson = panels.Select(p => new JsonObject
            {
                ["id"] = p.Id,
                ["title"] = p.Title,
                ["panelType"] = "StatCard",
                ["enabled"] = true,
                ["query"] = new JsonObject { ["sqlServer"] = "SELECT 1 AS v" },
            });
            var root = new JsonObject
            {
                ["dashboards"] = new JsonArray(new JsonObject
                {
                    ["id"] = "d1",
                    ["title"] = "d1",
                    ["panels"] = new JsonArray(panelJson.Cast<JsonNode?>().ToArray()),
                }),
            };
            File.WriteAllText(configPath, root.ToJsonString());

            var service = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance,
                configPath, Path.Combine(_dir, "dashboard-config.bak"), watchForChanges: false);
            var dashboard = service.Config.Dashboards.Single(d => d.Id == "d1");
            Assert.Equal(panels.Length, dashboard.Panels.Count);

            var dash = new DynamicDashboard();
            SetInjected(dash, "UserState", await LoopbackCircuitAsync());
            SetInjected(dash, "ConfigService", service);
            SetInjected(dash, "Logger", NullLogger<DynamicDashboard>.Instance);
            SetProperty(dash, "DashboardId", "d1");
            Set(dash, "Dashboard", dashboard);
            NeutraliseRender(dash);

            var modal = new PanelEditorModal();
            SetProperty(modal, "OnSave", new EventCallback<PanelDefinition>(null,
                (Func<PanelDefinition, Task>)(p => (Task)Invoke(dash, "DashSavePanel", p)!)));
            SetProperty(modal, "OnCancel", new EventCallback(null,
                (Action)(() => Set(dash, "_dashEditingPanel", null))));
            return (dash, dashboard, modal, configPath);
        }

        /// <summary>The edit button (<c>OnEdit="p =&gt; _dashEditingPanel = p"</c>), then the parameter pass
        /// DynamicDashboard's markup makes on its next render.</summary>
        private static void Open(DynamicDashboard dash, PanelEditorModal modal, PanelDefinition panel)
        {
            Set(dash, "_dashEditingPanel", panel);
            PassParameters(dash, modal);
        }

        /// <summary>What <c>&lt;PanelEditorModal IsVisible="_dashEditingPanel != null" Panel="_dashEditingPanel" ... /&gt;</c>
        /// does on each render of DynamicDashboard.</summary>
        private static void PassParameters(DynamicDashboard dash, PanelEditorModal modal)
        {
            var editing = (PanelDefinition?)Get(dash, "_dashEditingPanel");
            SetProperty(modal, "IsVisible", editing != null);
            SetProperty(modal, "Panel", editing);
            Invoke(modal, "OnParametersSet");
        }

        private static async Task SaveAsync(DynamicDashboard dash, PanelEditorModal modal)
        {
            await (Task)Invoke(modal, "Confirm")!;
            PassParameters(dash, modal);
        }

        private static async Task CancelAsync(DynamicDashboard dash, PanelEditorModal modal)
        {
            await (Task)Invoke(modal, "Cancel")!;
            PassParameters(dash, modal);
        }

        private static PanelDefinition Working(PanelEditorModal modal)
            => Assert.IsType<PanelDefinition>(Get(modal, "_working"));

        private static string[] SavedTitles(string path, string dashboardId)
        {
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var dashboard = root["dashboards"]!.AsArray().Single(d => string.Equals((string?)d!["id"], dashboardId, StringComparison.OrdinalIgnoreCase))!;
            return dashboard["panels"]!.AsArray().Select(p => (string)p!["title"]!).ToArray();
        }

        /// <summary>
        /// StateHasChanged needs a render handle, which only a renderer assigns. ComponentBase returns
        /// early while a render is already queued, so marking one queued makes the call a no-op here and
        /// nothing else. If the framework renames the field this fails loudly rather than passing.
        /// </summary>
        private static void NeutraliseRender(ComponentBase component)
        {
            var queued = typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.True(queued != null, "ComponentBase._hasPendingQueuedRender is gone; this test's off-renderer drive needs another way to make StateHasChanged a no-op.");
            queued!.SetValue(component, true);
        }

        private async Task<AppUserState> LoopbackCircuitAsync()
        {
            var rbacConfig = Path.Combine(_dir, "rbac-config.json");
            var rbacUsers = Path.Combine(_dir, "rbac-users.json");
            File.WriteAllText(rbacConfig, JsonSerializer.Serialize(new RbacConfig()));
            var rbac = new RbacService(NullLogger<RbacService>.Instance, rbacConfig, rbacUsers);

            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
            var services = new ServiceCollection();
            services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = ctx });

            var state = new AppUserState(HostEnvironmentInfo.BrowserHosted, rbac,
                services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            Assert.True(state.IsAuthorized("settings"), "the loopback fixture must be allowed to edit a layout, or the handler refuses before it saves");
            return state;
        }

        // ── Reflection helpers (the CredentialProtectionFailureTests shape) ─────────────────────

        private static object? Get(object target, string name)
        {
            var field = target.GetType().GetField(name, AnyInstance);
            Assert.True(field != null, $"{target.GetType().Name}.{name} not found");
            return field!.GetValue(target);
        }

        private static void Set(object target, string name, object? value)
        {
            var field = target.GetType().GetField(name, AnyInstance);
            Assert.True(field != null, $"{target.GetType().Name}.{name} not found");
            field!.SetValue(target, value);
        }

        private static object? GetProperty(object target, string name)
        {
            var property = target.GetType().GetProperty(name, AnyInstance);
            Assert.True(property != null, $"{target.GetType().Name}.{name} not found");
            return property!.GetValue(target);
        }

        private static void SetProperty(object target, string name, object? value)
        {
            var property = target.GetType().GetProperty(name, AnyInstance);
            Assert.True(property != null, $"{target.GetType().Name}.{name} not found");
            property!.SetValue(target, value);
        }

        private static void SetInjected(object target, string name, object value)
        {
            var property = target.GetType().GetProperty(name, AnyInstance);
            Assert.True(property != null && property.GetCustomAttributes(typeof(InjectAttribute), inherit: true).Any(),
                $"{target.GetType().Name}.{name} is not an injected property");
            property!.SetValue(target, value);
        }

        private static object? Invoke(object target, string name, params object?[] args)
        {
            var method = target.GetType().GetMethod(name, AnyInstance);
            Assert.True(method != null, $"{target.GetType().Name}.{name} not found");
            try { return method!.Invoke(target, args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        }
    }
}
