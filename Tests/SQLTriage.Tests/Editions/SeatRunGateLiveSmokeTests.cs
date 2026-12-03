/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// LIVE (FC-02): Full Diagnostics claims a seat in the free edition, so a second instance is refused.
/// INVOCATION: set U5A_LIVE_SEAT_TARGETS to two lab instances separated by '|', e.g.
/// "lpc:MSI\NEW2022|lpc:MSI\OLD2017", inside a slot-1 sql-probe window. Unarmed it is SKIPPED, and a
/// skip is UNTESTED, never a pass. The script configured here does not exist, so the only statements
/// sent are the gate's read-only fingerprint probe and the runner's session options: nothing is
/// installed on either instance.
///
/// Fix round 1 (V3-03, V3-04, INV-U5a-9, INV-U5a-10): U5A_LIVE_ALIAS_PAIR names ONE lab instance by two names
/// separated by '|', e.g. ".\new2022|lpc:MSI\NEW2022" (the brief's pair) or ".\AG2|lpc:MSI\AG2". The gate's
/// fingerprint probe is the only statement sent. Same window, same skip rule.
/// </summary>
public sealed class SeatRunGateLiveSmokeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-live-seat-" + Guid.NewGuid().ToString("N"));

    public SeatRunGateLiveSmokeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    [LiveFact("U5A_LIVE_SEAT_TARGETS")]
    public async Task Full_diagnostics_admits_every_instance_on_the_free_edition()
    {
        var targets = LiveFactAttribute.RequireArmed("U5A_LIVE_SEAT_TARGETS").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, targets.Length);

        var seats = new SeatRegister(new FakeBundleAccessor { Tier = Tier.Free }, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, "seats.db"), keyPath: Path.Combine(_dir, "seats.key"));
        var runner = new DiagnosticScriptRunner(
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, "c.json")),
            NullLogger<DiagnosticScriptRunner>.Instance, seats: seats);
        var config = new ScriptConfiguration
        {
            Id = "u5a-live", Name = "u5a-live", ScriptPath = "u5a-no-such-script.sql",
            ExecutionTest = string.Empty, ExecutionParameters = string.Empty, Enabled = true, TimeoutSeconds = 30,
        };

        // A7 (lane bundle-community-public-download): the free edition is unlimited, so both instances are admitted (then
        // fail on the absent script) and both are shown; this was the one-seat refusal of the second.
        foreach (var t in targets)
        {
            var run = await runner.ExecuteScriptAsync(config, Conn(t), t);
            Assert.False(run.ErrorMessage?.StartsWith("Not run:", StringComparison.Ordinal) == true, run.ErrorMessage);
            Assert.True(seats.IsSeated(t));
        }
    }

    [LiveFact("U5A_LIVE_ALIAS_PAIR")]
    public async Task Alias_of_the_seated_instance_is_admitted_live()
    {
        var pair = LiveFactAttribute.RequireArmed("U5A_LIVE_ALIAS_PAIR").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, pair.Length);
        var seats = new SeatRegister(new FakeBundleAccessor { Tier = Tier.Free }, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, "alias.db"), keyPath: Path.Combine(_dir, "alias.key"));
        Assert.Null(await SeatRunGate.AdmitAsync(seats, Conn(pair[0]).GetConnectionString(pair[0], "master"), pair[0], communityOnly: false, CancellationToken.None));
        Assert.Null(await SeatRunGate.AdmitAsync(seats, Conn(pair[1]).GetConnectionString(pair[1], "master"), pair[1], communityOnly: false, CancellationToken.None));
        Assert.Single(seats.Status().Rows);
    }

    [LiveFact("U5A_LIVE_ALIAS_PAIR")]
    public async Task Paid_over_seat_alias_runs_live()
    {
        var pair = LiveFactAttribute.RequireArmed("U5A_LIVE_ALIAS_PAIR").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, pair.Length);
        var bundle = new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1),
        };
        var seats = new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, "paid.db"), keyPath: Path.Combine(_dir, "paid.key"));
        Assert.Null(await SeatRunGate.AdmitAsync(seats, Conn(pair[0]).GetConnectionString(pair[0], "master"), pair[0], communityOnly: false, CancellationToken.None));
        Assert.Null(await SeatRunGate.AdmitAsync(seats, Conn(pair[1]).GetConnectionString(pair[1], "master"), pair[1], communityOnly: false, CancellationToken.None));
        Assert.Single(seats.Status().Rows);
    }

    private static ServerConnection Conn(string server) => new()
    {
        Id = "live", ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 15,
    };
}
