/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SQLTriage.Data.Models
{
    public class DashboardConfigRoot
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("dashboards")]
        public List<DashboardDefinition> Dashboards { get; set; } = new();

        [JsonPropertyName("supportQueries")]
        public Dictionary<string, QueryPair> SupportQueries { get; set; } = new();
    }

    public class DashboardDefinition
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("navTitle")]
        public string NavTitle { get; set; } = "";

        [JsonPropertyName("navIcon")]
        public string NavIcon { get; set; } = "📊";

        [JsonPropertyName("navCategory")]
        public string NavCategory { get; set; } = "Dashboards";

        [JsonPropertyName("navOrder")]
        public int NavOrder { get; set; } = 0;

        [JsonPropertyName("route")]
        public string Route { get; set; } = "";

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        /// <summary>When true, this dashboard only appears when Experimental mode is on.</summary>
        [JsonPropertyName("experimentalOnly")]
        public bool ExperimentalOnly { get; set; } = false;

        /// <summary>
        /// When true, this dashboard only appears on a FULL-tier bundle (or a dev machine via
        /// DevBridge). Used for full-edition surfaces such as the Check Catalog — free/community
        /// builds do not show the nav entry.
        /// </summary>
        [JsonPropertyName("fullTierOnly")]
        public bool FullTierOnly { get; set; } = false;

        /// <summary>
        /// Optional name of a database whose existence is required for this dashboard
        /// to function. When the connected server lacks this database, DynamicDashboard
        /// shows a "this dashboard requires database X" banner instead of running queries.
        /// Examples: "distribution" (replication), "msdb" (Agent jobs).
        /// </summary>
        [JsonPropertyName("requiresDatabase")]
        public string? RequiresDatabase { get; set; }

        /// <summary>
        /// Optional human role for the required database, used in the banner text.
        /// e.g. RequiresDatabase="distribution" + RequiresDatabaseRole="replication distributor"
        /// produces: "This server is not a replication distributor (requires the distribution database)."
        /// </summary>
        [JsonPropertyName("requiresDatabaseRole")]
        public string? RequiresDatabaseRole { get; set; }

        /// <summary>Data source: "sqlwatch" (default), "pm" (PerformanceMonitor), or "both"</summary>
        [JsonPropertyName("source")]
        public string Source { get; set; } = "sqlwatch";

        /// <summary>Default database context for all panels in this dashboard</summary>
        [JsonPropertyName("defaultDatabase")]
        public string DefaultDatabase { get; set; } = "master";

        [JsonPropertyName("showAllOption")]
        public bool ShowAllOption { get; set; } = false;

        [JsonPropertyName("panels")]
        public List<PanelDefinition> Panels { get; set; } = new();

        /// <summary>
        /// Optional tabs. When populated, the dashboard renders with a tab strip
        /// and <see cref="Panels"/> is ignored at render time (see <see cref="GetActivePanels"/>).
        /// Backward compatible: null/empty means single-page dashboard.
        /// </summary>
        [JsonPropertyName("tabs")]
        public List<DashboardTab>? Tabs { get; set; }

        /// <summary>
        /// Returns the panel set active for the given tab id, or Panels if Tabs is empty.
        /// Falls back to the first tab when tabId is null/unknown.
        /// </summary>
        public List<PanelDefinition> GetActivePanels(string? tabId = null)
        {
            if (Tabs == null || Tabs.Count == 0) return Panels;
            var tab = Tabs.FirstOrDefault(t => t.Id == tabId) ?? Tabs[0];
            return tab.Panels ?? new List<PanelDefinition>();
        }

        /// <summary>Returns true if this dashboard should be visible for the given source.</summary>
        public bool IsVisibleForSource(string source)
        {
            return Source == "both" || Source == source || string.IsNullOrEmpty(Source);
        }

        /// <summary>
        /// Every panel this dashboard owns, across BOTH shapes: the flat <see cref="Panels"/> list
        /// (single-page dashboards) and every <see cref="Tabs"/> entry's panels (tabbed dashboards,
        /// e.g. memory's Overview/Analysis split). Unlike <see cref="GetActivePanels"/>, this is not
        /// scoped to one tab — used by nav-visibility, which must see an opt-out panel regardless of
        /// which tab it lives on.
        /// </summary>
        public IEnumerable<PanelDefinition> AllPanels()
        {
            foreach (var panel in Panels)
                yield return panel;

            if (Tabs == null) yield break;
            foreach (var tab in Tabs)
            {
                if (tab.Panels == null) continue;
                foreach (var panel in tab.Panels)
                    yield return panel;
            }
        }
    }

    /// <summary>
    /// A tab within a dashboard. Panels in inactive tabs are not loaded — major perf win.
    /// </summary>
    public class DashboardTab
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("icon")]
        public string? Icon { get; set; }

        [JsonPropertyName("panels")]
        public List<PanelDefinition> Panels { get; set; } = new();
    }

    public class PanelDefinition
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        /// <summary>Description shown below chart titles, or as tooltip on stat cards</summary>
        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        /// <summary>Manual load-time estimate in ms — used for nav badges before first live measurement.</summary>
        [JsonPropertyName("expectedLoadMs")]
        public double? ExpectedLoadMs { get; set; }

        /// <summary>Panel complexity hint: "low" | "medium" | "high". Informs cost expectation.</summary>
        [JsonPropertyName("complexity")]
        public string? Complexity { get; set; }

        /// <summary>Data freshness hint: "realtime" | "recent" | "historical" | "static".</summary>
        [JsonPropertyName("dataFreshness")]
        public string? DataFreshness { get; set; }

        /// <summary>sql-check Ids this panel surfaces (e.g. ["TRIAGE_002","TRIAGE_012"]).</summary>
        [JsonPropertyName("relatedChecks")]
        public string[]? RelatedChecks { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        /// <summary>Data source: "sqlwatch" (default), "pm" (PerformanceMonitor), or "both". If empty, inherits from dashboard.</summary>
        [JsonPropertyName("source")]
        public string Source { get; set; } = "";

        /// <summary>TimeSeries, StatCard, BarGauge, DataGrid, CheckStatus, TextCard</summary>
        [JsonPropertyName("panelType")]
        public string PanelType { get; set; } = "TimeSeries";

        /// <summary>Line, Bar, Area (only for TimeSeries)</summary>
        [JsonPropertyName("chartType")]
        public string ChartType { get; set; } = "Line";

        [JsonPropertyName("height")]
        public int Height { get; set; } = 250;

        /// <summary>
        /// INERT (lane bundle-dashboard-refresh-default, 2026-10-26): no code schedules on this value. Every panel
        /// reloads on the ONE process-wide AutoRefreshService tick, whose interval is the install's refresh setting
        /// (INV-A). The property is kept only so stored configs round-trip; the editors no longer offer it. Guard:
        /// DashboardRefreshCensusTests, which goes red from the IL when any method outside the copy/clone allowlist
        /// reads it.
        /// </summary>
        [JsonPropertyName("refreshIntervalSeconds")]
        public int? RefreshIntervalSeconds { get; set; }

        /// <summary>
        /// for <c>TimeSeries</c> panels. When true, every sample is also written, downsampled, to the
        /// durable <c>metric_history</c> table, which outlives the cache, the 24-hour eviction sweep and
        /// a process restart — so the panel can show a real trend and the Baseline compare has a real
        /// 7-day-ago window to draw.
        ///
        /// <para>Default false, and that is a deliberate bound, not an oversight: retention costs disk
        /// on a client's production server. Turning it on for every TimeSeries panel would breach the
        /// cache size cap. See <c>MetricRetentionOptions</c> for the arithmetic.</para>
        /// </summary>
        [JsonPropertyName("retainHistory")]
        public bool RetainHistory { get; set; }

        [JsonPropertyName("layout")]
        public PanelLayout Layout { get; set; } = new();

        [JsonPropertyName("query")]
        public QueryPair Query { get; set; } = new();

        /// <summary>Default database context for this panel's queries</summary>
        [JsonPropertyName("defaultDatabase")]
        public string DefaultDatabase { get; set; } = "master";

        /// <summary>
        /// Panel-level override of the dashboard's <see cref="DashboardDefinition.RequiresDatabase"/>.
        /// <c>null</c> (unset) inherits the dashboard's requirement — the panel is gated exactly like
        /// the rest of the dashboard. <c>""</c> (explicit empty string) opts the panel OUT: it needs
        /// no database precondition even when the dashboard needs one, so it renders and loads on
        /// installs that don't have that database (e.g. a native panel living inside an otherwise
        /// PerfMon-gated dashboard). A distinct explicit db name is accepted by the schema but is not
        /// independently resolved — it currently behaves the same as an unset (inherited) value.
        /// </summary>
        [JsonPropertyName("requiresDatabase")]
        public string? RequiresDatabase { get; set; }

        // StatCard-specific
        [JsonPropertyName("statUnit")]
        public string StatUnit { get; set; } = "";

        [JsonPropertyName("statThresholdKey")]
        public string? StatThresholdKey { get; set; }

        // BarGauge-specific
        [JsonPropertyName("barGaugeThresholdKey")]
        public string? BarGaugeThresholdKey { get; set; }

        [JsonPropertyName("barGaugeUnitSuffix")]
        public string BarGaugeUnitSuffix { get; set; } = "%";

        // Value formatting
        /// <summary>Format for displaying values: N0 (integer), N2 (2 decimals), P0 (percent), 0.## GB, etc.</summary>
        [JsonPropertyName("valueFormat")]
        public string ValueFormat { get; set; } = "";

        // Conditional color formatting
        /// <summary>
        /// Color threshold rules evaluated in order. Last matching rule wins.
        /// If empty, falls back to StatThresholdKey or default blue.
        /// </summary>
        [JsonPropertyName("colorThresholds")]
        public List<ColorThresholdRule> ColorThresholds { get; set; } = new();

        // DataGrid-specific
        [JsonPropertyName("dataGridIsClickable")]
        public bool DataGridIsClickable { get; set; } = false;

        [JsonPropertyName("dataGridMaxRows")]
        public int DataGridMaxRows { get; set; } = 500;

        /// <summary>
        /// When > 0, the query uses a @TopRows parameter and the panel header shows an editable count.
        /// </summary>
        [JsonPropertyName("dataGridTopRows")]
        public int DataGridTopRows { get; set; } = 0;

        /// <summary>
        /// Column name whose value is executable SQL. Adds an Execute button per row with progress/cancel.
        /// </summary>
        [JsonPropertyName("actionColumn")]
        public string? ActionColumn { get; set; }

        /// <summary>
        /// When "query", the ActionColumn cell value is a SELECT that returns the actual DDL to execute (double-hop).
        /// When null or "direct", the cell value is executed as-is.
        /// </summary>
        [JsonPropertyName("actionColumnMode")]
        public string? ActionColumnMode { get; set; }

        /// <summary>
        /// Ordered list of column names to display in the DataGrid.
        /// When set, only these columns are shown, in this order.
        /// When null/empty, all columns from the query are shown in query order.
        /// </summary>
        [JsonPropertyName("dataGridColumns")]
        public List<string>? DataGridColumns { get; set; }

        /// <summary>
        /// Column-level color gradient rules for DataGrid cells.
        /// Each rule maps a column name to a color gradient based on the cell's numeric value.
        /// </summary>
        [JsonPropertyName("dataGridColumnColors")]
        public List<DataGridColumnColorRule>? DataGridColumnColors { get; set; }

        /// <summary>Gets the effective source, inheriting from dashboard if not specified.</summary>
        public string GetEffectiveSource(string dashboardSource)
        {
            return string.IsNullOrEmpty(Source) ? dashboardSource : Source;
        }

        /// <summary>Gets the effective default database, inheriting from dashboard if not specified.</summary>
        public string GetEffectiveDefaultDatabase(string dashboardDefaultDatabase)
        {
            return string.IsNullOrEmpty(DefaultDatabase) ? dashboardDefaultDatabase : DefaultDatabase;
        }

        /// <summary>Evaluates colorThresholds rules in order, returns last matching color. Falls back to default.</summary>
        public string GetThresholdColor(double value, string defaultColor = "#2196f3")
        {
            if (ColorThresholds == null || ColorThresholds.Count == 0)
                return defaultColor;

            string color = defaultColor;
            foreach (var rule in ColorThresholds)
            {
                if (rule.Matches(value))
                    color = rule.Color;
            }
            return color;
        }

        /// <summary>Formats a value according to the ValueFormat string.</summary>
        public string FormatValue(object? value)
        {
            if (value == null || string.IsNullOrEmpty(ValueFormat))
                return value?.ToString() ?? "";

            try
            {
                if (value is IFormattable formattable)
                {
                    return formattable.ToString(ValueFormat, System.Globalization.CultureInfo.InvariantCulture);
                }
                return value.ToString() ?? "";
            }
            catch
            {
                return value.ToString() ?? "";
            }
        }
    }

    public class PanelLayout
    {
        /// <summary>0 = special section (stats/gauges), 1 = left column, 2 = right column</summary>
        [JsonPropertyName("column")]
        public int Column { get; set; } = 1;

        [JsonPropertyName("order")]
        public int Order { get; set; } = 0;

        [JsonPropertyName("spanColumns")]
        public bool SpanColumns { get; set; } = false;
    }

    /// <summary>
    /// A single threshold rule: if value meets the operator + threshold, apply this color.
    /// Rules are evaluated in order; the last matching rule wins.
    /// </summary>
    public class ColorThresholdRule
    {
        /// <summary>Comparison operator: >=, >, <=, <, ==</summary>
        [JsonPropertyName("operator")]
        public string Operator { get; set; } = ">=";

        [JsonPropertyName("value")]
        public double Value { get; set; }

        /// <summary>Hex color e.g. #4caf50</summary>
        [JsonPropertyName("color")]
        public string Color { get; set; } = "#2196f3";

        /// <summary>Optional label for the editor, e.g. "Warning", "Critical"</summary>
        [JsonPropertyName("label")]
        public string Label { get; set; } = "";

        public bool Matches(double actual)
        {
            return Operator switch
            {
                ">=" => actual >= Value,
                ">" => actual > Value,
                "<=" => actual <= Value,
                "<" => actual < Value,
                "==" => Math.Abs(actual - Value) < 0.0001,
                _ => actual >= Value
            };
        }
    }

    /// <summary>
    /// Defines a color gradient for a DataGrid column based on numeric values.
    /// The gradient interpolates between minColor and maxColor across the data range.
    /// </summary>
    public class DataGridColumnColorRule
    {
        /// <summary>Column name to apply the gradient to (case-insensitive match).</summary>
        [JsonPropertyName("column")]
        public string Column { get; set; } = "";

        /// <summary>"higher-is-better", "higher-is-worse", or "text-match" (exact string match → matchColor).</summary>
        [JsonPropertyName("mode")]
        public string Mode { get; set; } = "higher-is-better";

        /// <summary>Color for the low end of the range. Default: muted/neutral.</summary>
        [JsonPropertyName("minColor")]
        public string MinColor { get; set; } = "";

        /// <summary>Color for the high end of the range. Default: bright green or red based on mode.</summary>
        [JsonPropertyName("maxColor")]
        public string MaxColor { get; set; } = "";

        /// <summary>For text-match mode: the exact string value that triggers the color.</summary>
        [JsonPropertyName("matchValue")]
        public string? MatchValue { get; set; }

        /// <summary>For text-match mode: the color to apply when the cell value equals matchValue.</summary>
        [JsonPropertyName("matchColor")]
        public string? MatchColor { get; set; }
    }

    public class QueryPair
    {
        /// <summary>Data source: "sqlwatch" (default), "pm" (PerformanceMonitor)</summary>
        [JsonPropertyName("source")]
        public string Source { get; set; } = "sqlwatch";

        [JsonPropertyName("sqlServer")]
        public string SqlServer { get; set; } = "";

        /// <summary>
        /// Optional fallback query for SQL Server 2017 and earlier (major version &lt; 15).
        /// Used when the connected instance lacks columns introduced in SQL Server 2019.
        /// </summary>
        [JsonPropertyName("sqlServerLegacy")]
        public string? SqlServerLegacy { get; set; }
    }
}
