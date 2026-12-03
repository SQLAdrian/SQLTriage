/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// only) and nothing the operator set changes; a custom alert gets none and notifies; and a hand edit to
/// <c>cause</c> on an outage alert changes nothing, because the kind is PRODUCT-owned (ProductSignalKinds reads the
/// embedded catalogue), and the service says so once.
/// </summary>
public sealed class SignalKindMergeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u3-kindmerge-" + Guid.NewGuid().ToString("N"));

    public SignalKindMergeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string Shipped() => AlertDefinitionMigrator.ReadShippedDefaults()!;

    [Fact]
    public void AnExistingInstallGainsTheKind_andNoOperatorFieldChanges()
    {
        var installed = JsonNode.Parse(Shipped())!.AsObject();
        foreach (var a in installed["alerts"]!.AsArray()) a!.AsObject().Remove("signalKind");
        var cpu = installed["alerts"]!.AsArray().Single(a => a!["id"]!.GetValue<string>() == "cpu_sql_usage")!.AsObject();
        cpu["enabled"] = false;                                     // operator settings
        cpu["sendEmail"] = true;
        installed["alerts"]!.AsArray().Add(new JsonObject { ["id"] = "my_custom_alert", ["name"] = "Mine", ["category"] = "performance" });

        Assert.True(AlertDefinitionMigrator.TryMerge(installed.ToJsonString(), Shipped(), out var merged, out var added));
        Assert.Contains("cpu_sql_usage.signalKind", added);

        var after = JsonNode.Parse(merged!)!["alerts"]!.AsArray();
        var cpuAfter = after.Single(a => a!["id"]!.GetValue<string>() == "cpu_sql_usage")!.AsObject();
        Assert.Equal("cause", cpuAfter["signalKind"]!.GetValue<string>());
        Assert.False(cpuAfter["enabled"]!.GetValue<bool>());
        Assert.True(cpuAfter["sendEmail"]!.GetValue<bool>());
        var custom = after.Single(a => a!["id"]!.GetValue<string>() == "my_custom_alert")!.AsObject();
        Assert.False(custom.ContainsKey("signalKind"));
    }

    [Fact]
    public void ACustomAlertHasNoKind_andNotifies()
    {
        var custom = new AlertDefinition { Id = "my_custom_alert" };
        Assert.False(custom.IsCause);
        Assert.True(AlertRouting.ShouldNotify(custom, true, "Warning", nameof(AlertBasisKind.FixedThreshold), false));
    }

    [Fact]
    public void AHandEditToCauseOnAnOutageAlert_stillNotifies_andIsSaidOnce()
    {
        var file = JsonNode.Parse(Shipped())!.AsObject();
        var down = file["alerts"]!.AsArray().Single(a => a!["id"]!.GetValue<string>() == "instance_unreachable")!.AsObject();
        down["signalKind"] = "cause";                             // the hand edit
        var path = Path.Combine(_dir, "alert-definitions.json");
        File.WriteAllText(path, file.ToJsonString());

        var log = new U3CapturingLogger<AlertDefinitionService>();
        var service = new AlertDefinitionService(log, path);
        var alert = service.GetAlert("instance_unreachable")!;

        Assert.Equal("cause", alert.SignalKind);                  // the file says cause (display only)...
        Assert.False(alert.IsCause);                              // ...the product says symptom
        Assert.True(AlertRouting.ShouldNotify(alert, true, "Warning", nameof(AlertBasisKind.FixedThreshold), false));
        var said = log.At(LogLevel.Information).Where(l => l.Contains("differs from the product's", StringComparison.Ordinal)).ToList();
        Assert.Single(said);
        Assert.Contains("instance_unreachable", said[0]);
    }
}
