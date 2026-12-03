/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using SQLTriage.Components.Layout;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-C (lane bundle-dashboard-refresh-default, 2026-10-26): the toolbar's pause/play state is remembered
    /// install-wide, written only by a caller allowed to change install settings (the same gate as the Refresh
    /// interval), and a dashboard that opened paused starts ticking when the operator presses Play.
    ///
    /// <para>There is no bUnit, and DynamicDashboard's DI graph is too wide for the static HtmlRenderer, so the
    /// components are built by reflection and their private methods invoked, as DashboardSavePanelIdentityTests and
    /// RbacRound6RegressionTests do. What this does NOT drive: InitializeDashboard itself (its call to
    /// ApplySavedAutoRefresh is proved from the IL by DashboardRefreshCensusTests, and its
    /// <c>if (AutoRefresh) RefreshService.Start()</c> by DashboardInitGateTests). Callers are real: an ENFORCED
    /// RbacService via <see cref="RbacRound8GateHarness"/>, an Admin circuit (allowed "settings") and a Viewer circuit
    /// (denied), each asserted before use.</para>
    /// </summary>
    public sealed class ToolbarAutoRefreshMemoryTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _path;
        private readonly RbacRound8GateHarness _rbac = new();

        public ToolbarAutoRefreshMemoryTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "toolbar-pause-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "user-settings.json");
        }

        public void Dispose()
        {
            _rbac.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static void Inject(object component, string name, object value)
        {
            var prop = component.GetType().GetProperty(name, Any);
            Assert.True(prop != null, component.GetType().Name + " has no property " + name);
            prop!.SetValue(component, value);
        }

        private static object? Field(object component, string name)
        {
            var field = component.GetType().GetField(name, Any);
            Assert.True(field != null, component.GetType().Name + " has no field " + name);
            return field!.GetValue(component);
        }

        private static object? Call(object component, string name, params object?[] args)
        {
            var method = component.GetType().GetMethod(name, Any);
            Assert.True(method != null, component.GetType().Name + " has no method " + name);
            return method!.Invoke(component, args);
        }

        private AppUserState Allowed()
        {
            var state = _rbac.Circuit(AppRoles.Admin);
            Assert.True(state.IsAuthorized("settings"), "the rig's Admin circuit must be allowed to change settings");
            return state;
        }

        private AppUserState Denied()
        {
            var state = _rbac.Circuit(AppRoles.Viewer);
            Assert.False(state.IsAuthorized("settings"), "the rig's Viewer circuit must be denied settings");
            return state;
        }

        private static DashboardToolbar Toolbar(AppUserState caller, UserSettingsService settings, AutoRefreshService timer, bool autoRefresh)
        {
            var toolbar = new DashboardToolbar();
            Inject(toolbar, "UserState", caller);
            Inject(toolbar, "UserSettings", settings);
            Inject(toolbar, "AutoRefreshService", timer);
            Inject(toolbar, nameof(DashboardToolbar.AutoRefresh), autoRefresh);
            return toolbar;
        }

        private static async Task ToggleAsync(DashboardToolbar toolbar) => await (Task)Call(toolbar, "ToggleAutoRefresh")!;

        private static AutoRefreshService NewTimer() => new(new ConfigurationBuilder().Build());

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_dashboard_opens_in_the_saved_pause_state(bool saved)
        {
            File.WriteAllText(_path, "{\"RefreshDefaultMovedTo300\":true,\"AutoRefresh\":" + (saved ? "true" : "false") + "}");
            var dash = new DynamicDashboard();
            Inject(dash, "UserSettings", new UserSettingsService(_path));
            Assert.True((bool)Field(dash, "AutoRefresh")!, "a new dashboard starts with AutoRefresh = true before its settings are applied");

            Call(dash, "ApplySavedAutoRefresh");

            Assert.Equal(saved, (bool)Field(dash, "AutoRefresh")!);
        }

        [Fact]
        public async Task A_pause_by_an_allowed_caller_is_saved_for_the_install()
        {
            using var timer = NewTimer();
            var toolbar = Toolbar(Allowed(), new UserSettingsService(_path), timer, autoRefresh: true);

            await ToggleAsync(toolbar);

            Assert.False(toolbar.AutoRefresh);
            Assert.False(new UserSettingsService(_path).GetAutoRefresh(), "the pause must be remembered across a restart");

            await ToggleAsync(toolbar);
            Assert.True(new UserSettingsService(_path).GetAutoRefresh(), "and Play must be remembered too");
        }

        [Fact]
        public async Task A_pause_by_a_denied_caller_pauses_its_own_view_and_saves_nothing()
        {
            using var timer = NewTimer();
            var toolbar = Toolbar(Denied(), new UserSettingsService(_path), timer, autoRefresh: true);

            await ToggleAsync(toolbar);

            Assert.False(toolbar.AutoRefresh, "a denied caller still pauses its own view");
            Assert.False(File.Exists(_path), "a denied caller's pause must not write the install's settings");
            Assert.True(new UserSettingsService(_path).GetAutoRefresh());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Play_on_a_dashboard_that_opened_paused_arms_the_refresh_timer(bool allowedCaller)
        {
            File.WriteAllText(_path, "{\"RefreshDefaultMovedTo300\":true,\"AutoRefresh\":false}");
            var settings = new UserSettingsService(_path);
            using var timer = NewTimer();
            Assert.False(timer.IsRunning, "a fresh process timer is not running, which is the state the defect needs");

            // The dashboard opens paused, so InitializeDashboard's `if (AutoRefresh) RefreshService.Start()` skips.
            var dash = new DynamicDashboard();
            Inject(dash, "UserSettings", settings);
            Call(dash, "ApplySavedAutoRefresh");
            Assert.False((bool)Field(dash, "AutoRefresh")!);
            Assert.False(timer.IsRunning);

            var toolbar = Toolbar(allowedCaller ? Allowed() : Denied(), settings, timer, autoRefresh: false);
            await ToggleAsync(toolbar);

            Assert.True(toolbar.AutoRefresh);
            Assert.True(timer.IsRunning, "Play must arm the process-wide timer, or the dashboard stays dead after un-pausing");
        }
    }
}
