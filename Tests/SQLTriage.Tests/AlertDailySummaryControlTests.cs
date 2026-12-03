/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// THE INVARIANT (I-7 of lane alert-routing-wiring, 2026-09-25): <b>every caption on the alert's
    /// daily-summary control is true.</b> Until this lane the editor offered "Include in daily summary
    /// email", bound to <c>AlertDefinition.IncludeInDailySummary</c>, which nothing read; and SQLTriage
    /// sends no daily summary email at all. The only daily summary is the portal document, full edition
    /// summary", bound to <c>AlertDefinition.ExcludeFromDailySummary</c>, offered only where the portal
    /// exists (<c>BuildModules.Portal</c>).
    ///
    /// <para><b>What guarantees what.</b> The BEHAVIOUR is guaranteed by
    /// <c>DailySummaryAlertFilterTests</c> (full profile): an excluded alert is left out and counted.
    /// This class runs on BOTH profiles and pins the model half by reflection and a JSON round trip.
    /// Its markup and doc-comment checks read CHARACTERS out of <c>Pages/Alerts.razor</c> and
    /// <c>Data/Models/AlertConfiguration.cs</c>, so they are a TRIPWIRE, not a guarantee: a reformat
    /// can defeat them in either direction (house rule, ruled 2026-09-11).</para>
    /// </summary>
    public class AlertDailySummaryControlTests
    {
        /// <summary>The model: the opt-out exists under its JSON name and defaults to false (included),
        /// and a definition file written before it existed reads false, which is why no migration is
        /// needed and no existing summary changes on upgrade (I-6).</summary>
        [Fact]
        public void TheOptOut_existsOnTheModel_andDefaultsToIncluded()
        {
            var p = typeof(AlertDefinition).GetProperty(nameof(AlertDefinition.ExcludeFromDailySummary));
            Assert.NotNull(p);
            Assert.Equal(typeof(bool), p!.PropertyType);
            Assert.Equal("excludeFromDailySummary", p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name);
            Assert.False(new AlertDefinition().ExcludeFromDailySummary);

            var old = JsonSerializer.Deserialize<AlertDefinition>("{\"id\":\"legacy\",\"includeInDailySummary\":true}")!;
            Assert.False(old.ExcludeFromDailySummary);
            Assert.True(old.IncludeInDailySummary);   // the old value still round-trips; nothing reads it

            var ticked = JsonSerializer.Deserialize<AlertDefinition>(
                JsonSerializer.Serialize(new AlertDefinition { Id = "t", ExcludeFromDailySummary = true }))!;
            Assert.True(ticked.ExcludeFromDailySummary);
        }

        /// <summary>No shipped alert is left out, so a fresh install's summary is unchanged too.</summary>
        [Fact]
        public void NoShippedAlert_isLeftOutOfTheSummary()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json");
            var file = JsonSerializer.Deserialize<AlertDefinitionsFile>(File.ReadAllText(path))!;
            Assert.NotEmpty(file.Alerts);
            Assert.Empty(file.Alerts.Where(a => a.ExcludeFromDailySummary).Select(a => a.Id));
        }

        /// <summary>TRIPWIRE (characters). The old tick's doc says nothing reads it, so the next reader
        /// does not wire it a second time.</summary>
        [Fact]
        public void TheOldDailySummaryTick_isDocumentedAsUnread()
        {
            var src = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Models", "AlertConfiguration.cs"));
            var decl = src.IndexOf("public bool IncludeInDailySummary", StringComparison.Ordinal);
            Assert.True(decl > 0, "IncludeInDailySummary's declaration was not found; this tripwire is measuring nothing");
            var docStart = src.LastIndexOf("/// <summary>", decl, StringComparison.Ordinal);
            var doc = src.Substring(docStart, decl - docStart);
            Assert.Contains("READ BY NOTHING", doc, StringComparison.Ordinal);
            Assert.DoesNotContain("sent once per day to the configured SMTP recipients", doc, StringComparison.Ordinal);
        }

        /// <summary>TRIPWIRE (characters). The editor binds the opt-out, inside a
        /// <c>BuildModules.Portal</c> guard, with a caption that says "portal" and never "email"; the
        /// old tick is no longer bound.</summary>
        [Fact]
        public void TheEditorOffersTheOptOut_onlyWhereThePortalExists_andNeverSaysEmail()
        {
            var razor = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Alerts.razor"));

            Assert.DoesNotContain("daily summary email", razor, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("_editingAlert.IncludeInDailySummary", razor, StringComparison.Ordinal);

            var bind = razor.IndexOf("@bind=\"_editingAlert.ExcludeFromDailySummary\"", StringComparison.Ordinal);
            Assert.True(bind > 0, "the editor does not bind ExcludeFromDailySummary");
            var guard = razor.LastIndexOf("@if (BuildModules.Portal)", bind, StringComparison.Ordinal);
            Assert.True(guard > 0, "the opt-out is not inside a BuildModules.Portal guard");
            var between = razor.Substring(guard, bind - guard);
            Assert.True(between.Count(c => c == '}') == 0,
                "a block closes between the BuildModules.Portal guard and the opt-out's binding, so the guard may not enclose it: "
                + between);

            var caption = razor.IndexOf("Leave out of the portal daily summary", bind, StringComparison.Ordinal);
            Assert.True(caption > bind && caption - bind < 200, "the opt-out's caption is not beside its checkbox");
        }
    }
}
