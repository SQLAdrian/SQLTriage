/* In the name of God, the Merciful, the Compassionate */

using System;
using System.ComponentModel;
using System.Security.Authentication;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// U8 C11.1: FixHints is ONE table, matched by exception TYPE and NUMBER, never by message text. A row per table
/// entry, including the inner-exception forms. Every SqlException here carries a message that names nothing, so a
/// matcher that read message text could not pass these rows (the mutation in builder-1/mutations proves it).
/// The certificate shape (Number -2146893019 with an inner Win32Exception(-2146893019)) is the one PROVED live on
/// 2026-10-10 (critic B, SB-16); 18456 uses State 1 because that is what a client receives (SB-15).
/// </summary>
public class FixHintsTests
{
    private const string Mute = "x";

    private static SqlException Sql(int number, byte state = 1) =>
        SqlExceptionTestFactory.Create(number, errorClass: 14, state: state, lineNumber: 0, server: "srv", message: Mute);

    [Fact]
    public void The_factory_really_sets_the_inner_exception()
    {
        // SA-12's shape guard: a silent fallback to an exception with no inner would make every inner row vacuous.
        var inner = new Win32Exception(FixHints.UntrustedRootCode);
        var ex = SqlExceptionTestFactory.CreateWithInner(0, 1, inner);
        ex.InnerException.Should().BeSameAs(inner);
        ex.Number.Should().Be(0);
    }

    [Theory]
    [InlineData(18456, FixHintKind.LoginFailed)]
    [InlineData(18452, FixHintKind.UntrustedDomain)]
    [InlineData(-1, FixHintKind.ServerUnreachable)]
    [InlineData(-2, FixHintKind.ServerUnreachable)]   // a connect timeout; a command timeout is QueryTimeoutWordingTests
    [InlineData(2, FixHintKind.ServerUnreachable)]
    [InlineData(53, FixHintKind.ServerUnreachable)]
    [InlineData(258, FixHintKind.ServerUnreachable)]
    [InlineData(1225, FixHintKind.ServerUnreachable)]   // refused on a GitHub runner, CI run 41796789604
    [InlineData(10061, FixHintKind.ServerUnreachable)]
    [InlineData(11001, FixHintKind.ServerUnreachable)]
    [InlineData(4060, FixHintKind.DatabaseUnavailable)]
    [InlineData(-2146893019, FixHintKind.CertificateUntrusted)]
    [InlineData(-2146893022, FixHintKind.CertificateNameMismatch)]
    public void A_sql_error_number_names_its_kind(int number, FixHintKind kind)
    {
        FixHints.For(Sql(number), FixContext.ConnectionTest)!.Kind.Should().Be(kind);
        FixHints.ForSqlError(number, FixContext.ConnectionTest)!.Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData(26)]      // SB-16: SNI error 26 surfaces as Number -1, so 26 is not a row
    [InlineData(208)]
    [InlineData(0)]
    public void A_number_outside_the_table_has_no_hint(int number)
    {
        FixHints.For(Sql(number), FixContext.ConnectionTest).Should().BeNull();
        FixHints.ForSqlError(number, FixContext.ConnectionTest).Should().BeNull();
    }

    [Fact]
    public void The_proved_certificate_shape_is_certificate_untrusted()
    {
        var ex = SqlExceptionTestFactory.CreateWithInner(FixHints.UntrustedRootCode, 1, new Win32Exception(FixHints.UntrustedRootCode));
        var hint = FixHints.For(ex, FixContext.ConnectionTest)!;
        hint.Kind.Should().Be(FixHintKind.CertificateUntrusted);
        FixHints.OffersCertificateTrust(hint).Should().BeTrue();
    }

    [Fact]
    public void An_inner_win32_untrusted_root_under_a_generic_number_is_certificate_untrusted()
    {
        // The certificate evidence wins over the outer number (-1 alone would be ServerUnreachable).
        var ex = SqlExceptionTestFactory.CreateWithInner(-1, 1, new Win32Exception(FixHints.UntrustedRootCode));
        FixHints.For(ex, FixContext.ConnectionTest)!.Kind.Should().Be(FixHintKind.CertificateUntrusted);
    }

    [Fact]
    public void An_inner_win32_wrong_principal_is_a_name_mismatch()
    {
        var ex = SqlExceptionTestFactory.CreateWithInner(0, 1, new Win32Exception(FixHints.WrongPrincipalCode));
        FixHints.For(ex, FixContext.ConnectionTest)!.Kind.Should().Be(FixHintKind.CertificateNameMismatch);
    }

    [Fact]
    public void An_inner_authentication_exception_is_certificate_untrusted()
    {
        var ex = SqlExceptionTestFactory.CreateWithInner(0, 1, new AuthenticationException(Mute));
        FixHints.For(ex, FixContext.ConnectionTest)!.Kind.Should().Be(FixHintKind.CertificateUntrusted);
    }

    [Fact]
    public void A_bare_certificate_exception_outside_a_sql_exception_is_matched_too()
    {
        FixHints.For(new AuthenticationException(Mute), FixContext.CheckRun)!.Kind.Should().Be(FixHintKind.CertificateUntrusted);
        FixHints.For(new InvalidOperationException(Mute, new Win32Exception(FixHints.WrongPrincipalCode)), FixContext.CheckRun)!
            .Kind.Should().Be(FixHintKind.CertificateNameMismatch);
    }

    [Fact]
    public void Message_text_alone_never_makes_a_hint()
    {
        // The certificate words in a message of an exception with no number and no certificate type: no hint.
        FixHints.For(new InvalidOperationException("The certificate chain was issued by an authority that is not trusted."),
            FixContext.ConnectionTest).Should().BeNull();
        FixHints.For(null, FixContext.ConnectionTest).Should().BeNull();
    }

    [Fact]
    public void The_cli_certificate_fix_names_the_flag_and_the_page_fix_names_the_button()
    {
        var ex = SqlExceptionTestFactory.CreateWithInner(FixHints.UntrustedRootCode, 1, new Win32Exception(FixHints.UntrustedRootCode));

        FixHints.For(ex, FixContext.Cli)!.TheFix.Should().Contain("--trust-server-certificate");
        FixHints.For(ex, FixContext.ConnectionTest)!.TheFix.Should().Contain("choose Trust this server's certificate");
        FixHints.For(ex, FixContext.ConnectionTest)!.TheFix.Should().NotContain("--trust-server-certificate");
        FixHints.ForSqlError(FixHints.WrongPrincipalCode, FixContext.Cli)!.TheFix.Should().Contain("--trust-server-certificate");
    }

    [Fact]
    public void Login_failed_text_follows_the_records_auth_type()
    {
        FixHints.ForSqlError(18456, FixContext.ConnectionTest, AuthenticationTypes.SqlServer)!.TheFix
            .Should().Contain("If the server accepts Windows sign-in only");
        FixHints.ForSqlError(18456, FixContext.ConnectionTest, AuthenticationTypes.Windows)!.TheFix
            .Should().Be("Check that this Windows account has a login on the server and that it is enabled.");
        FixHints.ForSqlError(18456, FixContext.ConnectionTest, null)!.TheFix
            .Should().Be("Check the login name, the authentication type, and that the login is enabled.");
    }

    [Fact]
    public void Only_the_two_certificate_kinds_offer_trust()
    {
        foreach (var kind in Enum.GetValues<FixHintKind>())
        {
            var h = new FixHint(kind, "a", "b", null);
            FixHints.OffersCertificateTrust(h).Should().Be(
                kind is FixHintKind.CertificateUntrusted or FixHintKind.CertificateNameMismatch, kind.ToString());
        }
        FixHints.OffersCertificateTrust(null).Should().BeFalse();
    }

    [Fact]
    public void Every_kind_has_text_in_every_context()
    {
        int[] anyNumberPerKind = { 18456, 18452, -1, -2, 4060, 300, FixHints.UntrustedRootCode, FixHints.WrongPrincipalCode };
        foreach (var ctx in Enum.GetValues<FixContext>())
            foreach (var n in anyNumberPerKind)
            {
                // D1 (I1): a 300 is the VIEW SERVER STATE hint only when its refusal names that permission.
                var h = FixHints.ForSqlError(n, ctx, AuthenticationTypes.SqlServer,
                    n == 300 ? PermissionReasonTests.Vss300 : null)!;
                h.WhatHappened.Should().NotBeNullOrWhiteSpace();
                h.TheFix.Should().NotBeNullOrWhiteSpace();
            }
    }
}
