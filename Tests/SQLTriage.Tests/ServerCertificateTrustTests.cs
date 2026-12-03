/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// U8 C10 (INV-8g), rule-6 surfaces: a decision table over the WHOLE input space of
/// <see cref="ServerCertificateTrust.Grant"/>, <see cref="ServerCertificateTrust.Revoke"/>,
/// <see cref="ServerCertificateTrust.ApplyDialogChoice"/> and <see cref="ServerCertificateTrust.FlagFor"/>, plus
/// <see cref="ServerConnection.TrustIsLegacy"/> and the Servers page's trust handler
/// (<see cref="ServerCertificateTrust.TrustAfterError"/>). A gate finding that needs a NEW input or branch in one of
/// these is a brief defect (rule 6), not a fix round.
/// </summary>
public class ServerCertificateTrustTests
{
    private static readonly DateTime NowUtc = new(2026, 10, 10, 1, 2, 3, DateTimeKind.Utc);
    private static readonly DateTime EarlierUtc = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    // The four stored states a record can be in.
    public enum State { Untrusted, Legacy, Granted }

    private static ServerConnection Make(State s, string server = "srv")
    {
        var c = new ServerConnection { ServerNames = server };
        switch (s)
        {
            case State.Legacy:
                c.TrustServerCertificate = true;   // a pre-N2 stored value: true with no grant
                break;
            case State.Granted:
                ServerCertificateTrust.Grant(c, "an earlier grant", EarlierUtc);
                break;
        }
        return c;
    }

    // ── TrustIsLegacy ────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void Legacy_is_true_only_for_trust_with_no_grant_time(bool trust, bool hasTime, bool legacy)
    {
        var c = new ServerConnection
        {
            TrustServerCertificate = trust,
            TrustServerCertificateGrantedUtc = hasTime ? EarlierUtc : null,
        };
        c.TrustIsLegacy.Should().Be(legacy);
    }

    // ── Grant ────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(State.Untrusted)]
    [InlineData(State.Legacy)]
    [InlineData(State.Granted)]
    public void Grant_sets_the_flag_the_reason_and_the_time_from_any_state(State from)
    {
        var c = Make(from);
        ServerCertificateTrust.Grant(c, ServerCertificateTrust.ReasonAfterError, NowUtc);

        c.TrustServerCertificate.Should().BeTrue();
        c.TrustServerCertificateReason.Should().Be(ServerCertificateTrust.ReasonAfterError);
        c.TrustServerCertificateGrantedUtc.Should().Be(NowUtc);
        c.TrustServerCertificateGrantedUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
        c.TrustIsLegacy.Should().BeFalse();
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Grant_stores_a_utc_time_whatever_kind_it_is_given(DateTimeKind kind)
    {
        var given = kind == DateTimeKind.Local ? NowUtc.ToLocalTime() : DateTime.SpecifyKind(NowUtc, kind);
        var c = Make(State.Untrusted);
        ServerCertificateTrust.Grant(c, ServerCertificateTrust.ReasonTicked, given);

        c.TrustServerCertificateGrantedUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
        c.TrustServerCertificateGrantedUtc.Should().Be(NowUtc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Grant_without_a_reason_is_refused_and_changes_nothing(string? reason)
    {
        var c = Make(State.Untrusted);
        var act = () => ServerCertificateTrust.Grant(c, reason!, NowUtc);
        act.Should().Throw<ArgumentException>();
        c.TrustServerCertificate.Should().BeFalse();
        c.TrustServerCertificateReason.Should().BeNull();
        c.TrustServerCertificateGrantedUtc.Should().BeNull();
    }

    [Fact]
    public void Grant_and_revoke_refuse_a_null_record()
    {
        ((Action)(() => ServerCertificateTrust.Grant(null!, "r", NowUtc))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ServerCertificateTrust.Revoke(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => ServerCertificateTrust.ApplyDialogChoice(null!, null, NowUtc))).Should().Throw<ArgumentNullException>();
    }

    // ── Revoke ───────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(State.Untrusted)]
    [InlineData(State.Legacy)]
    [InlineData(State.Granted)]
    public void Revoke_clears_the_flag_the_reason_and_the_time_from_any_state(State from)
    {
        var c = Make(from);
        ServerCertificateTrust.Revoke(c);
        c.TrustServerCertificate.Should().BeFalse();
        c.TrustServerCertificateReason.Should().BeNull();
        c.TrustServerCertificateGrantedUtc.Should().BeNull();
        c.TrustIsLegacy.Should().BeFalse();
    }

    // ── ApplyDialogChoice: ticked {yes,no} x stored {none, untrusted, legacy, granted} x target {clean, stale} ──

    public static IEnumerable<object?[]> DialogRows()
    {
        foreach (var ticked in new[] { true, false })
            foreach (var stored in new State?[] { null, State.Untrusted, State.Legacy, State.Granted })
                foreach (var staleTarget in new[] { false, true })
                    yield return new object?[] { ticked, stored, staleTarget };
    }

    [Theory]
    [MemberData(nameof(DialogRows))]
    public void The_dialog_save_rule_over_its_whole_input_space(bool ticked, State? stored, bool staleTarget)
    {
        var storedRecord = stored is { } s ? Make(s) : null;
        var target = new ServerConnection { ServerNames = "srv", TrustServerCertificate = ticked };
        if (staleTarget)
        {
            // Whatever the dialog copy carried in (an EditConnection copy of a since-changed record) must not decide.
            target.TrustServerCertificateReason = "stale";
            target.TrustServerCertificateGrantedUtc = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        ServerCertificateTrust.ApplyDialogChoice(target, storedRecord, NowUtc);

        if (!ticked)
        {
            target.TrustServerCertificate.Should().BeFalse("unticked revokes");
            target.TrustServerCertificateReason.Should().BeNull();
            target.TrustServerCertificateGrantedUtc.Should().BeNull();
            return;
        }

        target.TrustServerCertificate.Should().BeTrue();
        switch (stored)
        {
            case null:
            case State.Untrusted:
                target.TrustServerCertificateReason.Should().Be(ServerCertificateTrust.ReasonTicked, "a new tick is a grant");
                target.TrustServerCertificateGrantedUtc.Should().Be(NowUtc);
                break;
            case State.Legacy:
                target.TrustServerCertificateReason.Should().BeNull("a legacy record stays legacy until re-ticked");
                target.TrustServerCertificateGrantedUtc.Should().BeNull();
                target.TrustIsLegacy.Should().BeTrue();
                break;
            case State.Granted:
                target.TrustServerCertificateReason.Should().Be("an earlier grant", "an edit that keeps the tick keeps the grant");
                target.TrustServerCertificateGrantedUtc.Should().Be(EarlierUtc);
                break;
        }
    }

    /// <summary>
    /// The servers axis (lane bundle-census-blind-spots M1, U8 stage-3 gate G1-09, ruling R1): a ticked save keeps the
    /// stored grant only when every host the target lists is one the stored record listed (OrdinalIgnoreCase). A target
    /// that adds a host REVOKES: the dialog's tick was pre-filled from the stored record, so it is not a fresh choice.
    /// </summary>
    [Theory]
    [InlineData(State.Granted, "srv", "srv", true)]              // same set
    [InlineData(State.Granted, "a\nb", "B\na", true)]            // same set, any order or case
    [InlineData(State.Granted, "a\nb", "a", true)]               // strict subset
    [InlineData(State.Granted, "srv", "srv\nnew", false)]        // a host not in stored
    [InlineData(State.Granted, "srv", "other", false)]           // repointed to another host
    [InlineData(State.Granted, "", "srv", false)]                // stored list blank, target non-blank
    [InlineData(State.Legacy, "srv", "SRV", true)]
    [InlineData(State.Legacy, "a\nb", "b", true)]
    [InlineData(State.Legacy, "srv", "srv\nnew", false)]
    [InlineData(State.Legacy, "", "srv", false)]
    public void A_ticked_save_keeps_the_stored_trust_only_for_the_hosts_it_covered(
        State stored, string storedServers, string targetServers, bool kept)
    {
        var storedRecord = Make(stored, storedServers);
        var target = new ServerConnection { ServerNames = targetServers, TrustServerCertificate = true };

        ServerCertificateTrust.ApplyDialogChoice(target, storedRecord, NowUtc);

        if (kept)
        {
            target.TrustServerCertificate.Should().BeTrue();
            target.TrustServerCertificateReason.Should().Be(storedRecord.TrustServerCertificateReason);
            target.TrustServerCertificateGrantedUtc.Should().Be(storedRecord.TrustServerCertificateGrantedUtc);
        }
        else
        {
            target.TrustServerCertificate.Should().BeFalse("a host the grant never covered revokes the trust (G1-09)");
            target.TrustServerCertificateReason.Should().BeNull();
            target.TrustServerCertificateGrantedUtc.Should().BeNull();
        }
    }

    [Fact]
    public void Edit_tick_grants_edit_keep_keeps_untick_revokes()
    {
        // SA-10's three named rows, end to end on one record.
        var stored = Make(State.Untrusted);
        var edit = new ServerConnection { Id = stored.Id, TrustServerCertificate = true };
        ServerCertificateTrust.ApplyDialogChoice(edit, stored, NowUtc);
        edit.TrustServerCertificateReason.Should().Be(ServerCertificateTrust.ReasonTicked);

        var keep = new ServerConnection { Id = edit.Id, TrustServerCertificate = true };
        ServerCertificateTrust.ApplyDialogChoice(keep, edit, NowUtc.AddDays(1));
        keep.TrustServerCertificateGrantedUtc.Should().Be(NowUtc, "keeping the tick does not move the grant time");

        var untick = new ServerConnection { Id = keep.Id, TrustServerCertificate = false };
        ServerCertificateTrust.ApplyDialogChoice(untick, keep, NowUtc);
        untick.TrustServerCertificate.Should().BeFalse();
        untick.TrustServerCertificateReason.Should().BeNull();
    }

    // ── FlagFor ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void FlagFor_a_blank_name_is_false(string? name)
    {
        var mgr = new FakeConnections(Make(State.Granted, "srv"));
        ServerCertificateTrust.FlagFor(mgr, name).Should().BeFalse();
    }

    [Fact]
    public void FlagFor_with_no_manager_is_false() =>
        ServerCertificateTrust.FlagFor(null, "srv").Should().BeFalse();

    [Theory]
    [InlineData(State.Untrusted, "srv", false)]
    [InlineData(State.Legacy, "srv", true)]
    [InlineData(State.Granted, "srv", true)]
    [InlineData(State.Granted, "SRV", true)]          // OrdinalIgnoreCase
    [InlineData(State.Granted, " srv ", true)]        // trimmed
    [InlineData(State.Granted, "other", false)]       // no record lists it
    [InlineData(State.Granted, "sr", false)]          // never a substring match
    public void FlagFor_by_name(State state, string name, bool expected)
    {
        var mgr = new FakeConnections(Make(state, "first\nsrv"));
        ServerCertificateTrust.FlagFor(mgr, name).Should().Be(expected);
    }

    [Theory]
    [InlineData(State.Untrusted, false)]
    [InlineData(State.Granted, true)]
    public void FlagFor_by_record_id(State state, bool expected)
    {
        var rec = Make(state, "srv");
        ServerCertificateTrust.FlagFor(new FakeConnections(rec), rec.Id).Should().Be(expected);
    }

    [Theory]
    [InlineData(State.Untrusted, State.Granted, false)]
    [InlineData(State.Granted, State.Untrusted, true)]
    public void FlagFor_takes_the_first_record_that_lists_the_name(State first, State second, bool expected)
    {
        var mgr = new FakeConnections(Make(first, "srv"), Make(second, "srv"));
        ServerCertificateTrust.FlagFor(mgr, "srv").Should().Be(expected);
    }

    // ── TrustAfterError (the Servers page's "Trust this server's certificate" handler) ───────────

    [Fact]
    public void Trust_after_error_grants_with_the_after_error_reason_saves_once_and_audits()
    {
        var rec = Make(State.Untrusted);
        var mgr = new FakeConnections(rec);
        var audits = new List<(string?, string?)>();

        var saved = ServerCertificateTrust.TrustAfterError(mgr, rec.Id, canManageServers: true, NowUtc, (o, n) => audits.Add((o, n)));

        saved.Should().BeSameAs(rec);
        rec.TrustServerCertificate.Should().BeTrue();
        rec.TrustServerCertificateReason.Should().Be(ServerCertificateTrust.ReasonAfterError);
        rec.TrustServerCertificateGrantedUtc.Should().Be(NowUtc);
        mgr.Updates.Should().Be(1);
        audits.Should().Equal(("false", "true"));
    }

    [Fact]
    public void Trust_after_error_without_manage_servers_changes_nothing()
    {
        var rec = Make(State.Untrusted);
        var mgr = new FakeConnections(rec);
        var audited = false;

        ServerCertificateTrust.TrustAfterError(mgr, rec.Id, canManageServers: false, NowUtc, (_, _) => audited = true).Should().BeNull();

        rec.TrustServerCertificate.Should().BeFalse();
        mgr.Updates.Should().Be(0);
        audited.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-such-id")]
    public void Trust_after_error_for_no_record_changes_nothing(string? id)
    {
        var mgr = new FakeConnections(Make(State.Untrusted));
        ServerCertificateTrust.TrustAfterError(mgr, id, true, NowUtc, null).Should().BeNull();
        mgr.Updates.Should().Be(0);
    }

    [Fact]
    public void A_refused_save_leaves_the_record_as_it_was_and_audits_nothing()
    {
        var rec = Make(State.Legacy);
        var mgr = new FakeConnections(rec) { Refuse = true };
        var audited = false;

        ServerCertificateTrust.TrustAfterError(mgr, rec.Id, true, NowUtc, (_, _) => audited = true).Should().BeNull();

        rec.TrustServerCertificate.Should().BeTrue();
        rec.TrustServerCertificateReason.Should().BeNull();
        rec.TrustServerCertificateGrantedUtc.Should().BeNull();
        rec.TrustIsLegacy.Should().BeTrue();
        audited.Should().BeFalse();
    }

    // ── a minimal manager: only the members ServerCertificateTrust reads ─────────────────────────

    internal sealed class FakeConnections : IServerConnectionManager
    {
        private readonly List<ServerConnection> _list;
        public FakeConnections(params ServerConnection[] list) => _list = list.ToList();
        public bool Refuse { get; set; }
        public int Updates { get; private set; }

        public event Action? OnConnectionChanged { add { } remove { } }
        public List<ServerConnection> GetConnections() => _list.ToList();
        public List<ServerConnection> GetEnabledConnections() => _list.ToList();
        public string[] GetEnabledServerNames() => _list.SelectMany(c => c.GetServerList()).ToArray();
        public ServerConnection? GetConnection(string id) => _list.FirstOrDefault(c => c.Id == id);
        public ServerConnection? GetDefaultConnection() => _list.FirstOrDefault();
        public ServerConnection? CurrentServer => null;
        public ConnectionChangeResult AddConnection(ServerConnection connection) => throw new NotSupportedException();
        public ConnectionChangeResult UpdateConnection(ServerConnection connection)
        {
            Updates++;
            return Refuse ? ConnectionChangeResult.Refused("refused by the test") : ConnectionChangeResult.Ok;
        }
        public ConnectionChangeResult RemoveConnection(string id) => throw new NotSupportedException();
        public ConnectionRetargetOutcome SetCurrentServer(string? serverId, ConnectionRetargetGrant grant) => throw new NotSupportedException();
        public void UpdateSuccessfulServers(string connectionId, List<string> successfulServers) => throw new NotSupportedException();
        public bool DiscoveryCompleted => false;
        public (string[] instances, Dictionary<string, string> instanceToConnId, HashSet<string> connectionsWithSqlWatch) GetDiscoveryCache()
            => throw new NotSupportedException();
        public void CacheDiscoveryResults(string[] instances, Dictionary<string, string> instanceToConnId, HashSet<string> connectionsWithSqlWatch)
            => throw new NotSupportedException();
    }
}
