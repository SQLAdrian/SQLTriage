/* In the name of God, the Merciful, the Compassionate */
/*
 * FixHints (U8 C11, CX1 stage 1): ONE table in which an error names its fix.
 *
 * INVARIANT: a hint is chosen by exception TYPE and NUMBER, never by message text. Message text changes with the
 * SqlClient version, the server's language and the OS; a number does not. Guard: FixHintsTests (a row per table
 * entry, including the inner-exception forms; a mutation that matches the certificate row by message text turns the
 * inner-exception rows red).
 *
 * This is the ONE table for an error's fix (rule 2a). The ErrorCatalog code was deleted 2026-10-20 (lane
 * errorcatalog-fate, guarded by SingleFixTableCensusTests). Stage 2 (U9) adds mail, TLS handshake and IO kinds here.
 *
 * Shapes, with their evidence:
 *  - Certificate not trusted: SqlException.Number -2146893019 (0x80090325 SEC_E_UNTRUSTED_ROOT) with an inner
 *    Win32Exception(-2146893019). PROVED live 2026-10-10 by critic B (SB-16). The inner AuthenticationException form
 *    is matched too, as the brief wrote it (BELIEVE: managed SNI raises it).
 *  - Certificate names another computer: -2146893022 (0x80090322 SEC_E_WRONG_PRINCIPAL), same two forms. BELIEVE.
 *  - 18456 reaches the client with State 1 whatever the server logged (PROVED, SB-15), so there is no
 *    "Windows-only server" row keyed on state 58: the LoginFailed fix text depends on the record's auth type instead.
 *  - SNI error 26 (instance not found) surfaces as Number -1, so 26 is not a row (SB-16).
 *  - Number -2 is BOTH a connect timeout and a command timeout, and nothing on the exception tells them apart. INVARIANT
 *    (lane bundle-client-reported-sqltriage-bugs, GAP-1): a check that timed out says it timed out; a connect timeout keeps
 *    "could not reach". Only the call site knows, because only it knows the connection was already open, so it says so
 *    with FixContext.CheckQuery or FixContext.OwnLimitQuery. Census: QueryTimeoutWordingTests.Every_query_step_says_its_connection_was_open.
 */

using System;
using System.ComponentModel;
using System.Security.Authentication;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

/// <summary>Where the hint is shown. The fix wording names what that surface offers.</summary>
public enum FixContext
{
    ConnectionTest, CheckRun, NotificationTest, AzureBlobTest, InstallPath, Cli,

    /// <summary>A check's query, on a connection ALREADY OPEN, whose limit is Query Timeout on the Settings page.</summary>
    CheckQuery,

    /// <summary>Any other query on a connection ALREADY OPEN, whose limit is its own (a script's step, a Quick Check's cap).</summary>
    OwnLimitQuery,
}

public enum FixHintKind
{
    CertificateUntrusted,
    CertificateNameMismatch,
    LoginFailed,
    UntrustedDomain,
    ServerUnreachable,
    CommandTimedOut,
    DatabaseUnavailable,
    ViewServerStateDenied,
}

/// <param name="WhatHappened">One plain sentence: what the error means.</param>
/// <param name="TheFix">One plain sentence: what to do, worded for the <see cref="FixContext"/>.</param>
/// <param name="WhyAnchor">An in-app anchor that explains more, or null.</param>
public sealed record FixHint(FixHintKind Kind, string WhatHappened, string TheFix, string? WhyAnchor);

public static class FixHints
{
    /// <summary>SEC_E_UNTRUSTED_ROOT (0x80090325).</summary>
    public const int UntrustedRootCode = -2146893019;

    /// <summary>SEC_E_WRONG_PRINCIPAL (0x80090322).</summary>
    public const int WrongPrincipalCode = -2146893022;

    // The number rows. Certificate codes are matched first and anywhere in the chain (see For).
    private static readonly (int Number, FixHintKind Kind)[] NumberRows =
    {
        (UntrustedRootCode, FixHintKind.CertificateUntrusted),
        (WrongPrincipalCode, FixHintKind.CertificateNameMismatch),
        (18456, FixHintKind.LoginFailed),
        (18452, FixHintKind.UntrustedDomain),
        (-1, FixHintKind.ServerUnreachable),
        (-2, FixHintKind.ServerUnreachable),
        (2, FixHintKind.ServerUnreachable),
        (53, FixHintKind.ServerUnreachable),
        (258, FixHintKind.ServerUnreachable),     // SNI connect timed out (WAIT_TIMEOUT). PROVED by CliPreflightHintTests
        (1225, FixHintKind.ServerUnreachable),    // connection refused (ERROR_CONNECTION_REFUSED, inner Win32 1225). PROVED by
                                                  // CliPreflightHintTests on CI run 41796789604 (loopback port 1 on a GitHub runner)
        (10061, FixHintKind.ServerUnreachable),   // TCP connection refused (WSAECONNREFUSED). BELIEVE: not yet observed
                                                  // (loopback port 1 times out as 258 or is refused as 1225 first)
        (11001, FixHintKind.ServerUnreachable),   // host name not found (WSAHOST_NOT_FOUND). PROVED by CliPreflightHintTests
        (4060, FixHintKind.DatabaseUnavailable),
        (300, FixHintKind.ViewServerStateDenied),
    };

    /// <summary>
    /// The hint for <paramref name="ex"/>, walking it and its InnerException chain; null when no row matches.
    /// Certificate evidence anywhere in the chain wins over any number row, because a certificate failure is often
    /// wrapped in a SqlException whose own number is generic. <paramref name="authType"/> is the record's
    /// <see cref="ServerConnection.EffectiveAuthType"/>; it chooses the LoginFailed wording.
    /// </summary>
    public static FixHint? For(Exception? ex, FixContext ctx, string? authType = null)
    {
        // ONE WALK (W2-12): ErrorClassifierOf reads the chain and this method only words its answer, so the Live
        // Timeline (which stores the key) and every surface that holds the exception can never disagree. A
        // certificate key is one of the two certificate codes, and both are number rows, so ForNumber builds the
        // same hint the certificate pass built here before. Guard: FixHintsTests, and
        // FixHintsOneWalkTests.For_reads_the_chain_only_through_ErrorClassifierOf.
        var (number, namesServerState) = ErrorClassifierOf(ex);
        return number is { } n ? ForNumber(n, ctx, authType, namesServerState) : null;
    }

    /// <summary>The hint for a SQL error number; null when the number is not in the table. D1 (I1): Msg 300 is the
    /// VIEW SERVER STATE hint only when <paramref name="message"/> names a server-state permission
    /// (<see cref="PermissionReason.IsServerStateRefusal"/>); a 300 naming another permission, or with no text, has no hint.</summary>
    public static FixHint? ForSqlError(int number, FixContext ctx, string? authType = null, string? message = null)
        => ForNumber(number, ctx, authType, PermissionReason.IsServerStateRefusal(message));

    /// <summary>The hint for a SQL error number with a pre-classified server-state refusal flag so callers never pass exception text.</summary>
    public static FixHint? ForSqlErrorNumber(int number, FixContext ctx, string? authType = null, bool namesServerState = false)
        => ForNumber(number, ctx, authType, namesServerState);

    /// <summary>
    /// Extracts the FixHints lookup key (error code + VIEW SERVER STATE refusal boolean) without returning any exception message text.
    /// </summary>
    public static (int? ErrorNumber, bool ServerStateDenied) ErrorClassifierOf(Exception? ex)
    {
        if (ex is null) return (null, false);

        // Pass 1: certificate shapes, by TYPE and NUMBER only, anywhere in the chain.
        for (var e = ex; e != null; e = e.InnerException)
        {
            var kind = CertificateKindOf(e);
            if (kind == FixHintKind.CertificateUntrusted) return (UntrustedRootCode, false);
            if (kind == FixHintKind.CertificateNameMismatch) return (WrongPrincipalCode, false);
        }

        // Pass 2: the first SqlException in the chain, by its number. D1: the refusal text is CLASSIFIED here, by the
        // bool classifier PermissionReason.IsServerStateRefusal, and only the bool goes on; no message string leaves
        // this method (DataExceptionTextCensusTests.No_non_component_method_lets_exception_text_reach_a_result_a_row_or_an_HTTP_body).
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is SqlException sql)
                return (sql.Number,
                    PermissionReason.IsServerStateRefusal(sql.Errors.Count > 0 ? sql.Errors[0].Message : sql.Message));
        }
        return (null, false);
    }

    /// <summary>The hint for a SQL error number, given whether its refusal text names a server-state permission
    /// (classified by the caller; this method never sees the text).</summary>
    private static FixHint? ForNumber(int number, FixContext ctx, string? authType, bool namesServerState)
    {
        if (number == 300 && !namesServerState) return null;
        if (number == ServerAnswerClassifier.CommandTimeoutNumber && ctx is FixContext.CheckQuery or FixContext.OwnLimitQuery)
            return Build(FixHintKind.CommandTimedOut, ctx, authType);
        foreach (var row in NumberRows)
            if (row.Number == number) return Build(row.Kind, ctx, authType);
        return null;
    }

    /// <summary>
    /// The certificate hint whose own sentence <paramref name="text"/> carries, built for <paramref name="ctx"/>; null when
    /// none does. For a surface that receives the run gate's not-run sentence (InstanceFingerprintProbe.FailureText wrote
    /// the hint into it, CheckRun wording) and must decide whether to offer "Trust this server's certificate" (Onboarding,
    /// INV-LE R2-1). It matches this class's OWN authored sentence, never a driver's message.
    /// </summary>
    public static FixHint? CertificateHintIn(string? text, FixContext ctx)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var kind in new[] { FixHintKind.CertificateUntrusted, FixHintKind.CertificateNameMismatch })
        {
            var h = Build(kind, ctx, null);
            if (text.Contains(h.WhatHappened, StringComparison.Ordinal)) return h;
        }
        return null;
    }

    /// <summary>
    /// Every sentence <see cref="SafeErrorText"/> can compose from a hint ("WhatHappened TheFix"): every kind, every
    /// <see cref="FixContext"/>, every LoginFailed wording. The closed set <see cref="SafeErrorText.ForPersisted"/>
    /// passes through unchanged (lane handled-exception-text-in-results-and-api, 2026-10-27).
    /// </summary>
    internal static IEnumerable<string> CatalogueSentences()
    {
        foreach (FixHintKind kind in Enum.GetValues(typeof(FixHintKind)))
            foreach (FixContext ctx in Enum.GetValues(typeof(FixContext)))
                foreach (var auth in new string?[] { null, AuthenticationTypes.SqlServer, AuthenticationTypes.Windows })
                {
                    var h = Build(kind, ctx, auth);
                    yield return h.WhatHappened + " " + h.TheFix;
                }
    }

    /// <summary>True when the hint is a certificate failure that "Trust this server's certificate" would answer.</summary>
    public static bool OffersCertificateTrust(FixHint? h) =>
        h?.Kind is FixHintKind.CertificateUntrusted or FixHintKind.CertificateNameMismatch;

    private static FixHintKind? CertificateKindOf(Exception e) => e switch
    {
        SqlException s when s.Number == UntrustedRootCode => FixHintKind.CertificateUntrusted,
        SqlException s when s.Number == WrongPrincipalCode => FixHintKind.CertificateNameMismatch,
        Win32Exception w when w.NativeErrorCode == UntrustedRootCode => FixHintKind.CertificateUntrusted,
        Win32Exception w when w.NativeErrorCode == WrongPrincipalCode => FixHintKind.CertificateNameMismatch,
        AuthenticationException => FixHintKind.CertificateUntrusted,
        _ => null,
    };

    private static string TrustChoice(FixContext ctx) => ctx switch
    {
        FixContext.Cli => "run the command again with --trust-server-certificate",
        FixContext.ConnectionTest => "choose Trust this server's certificate",
        _ => "edit the server on the Servers page and use its connection test to trust this server's certificate",
    };

    private static FixHint Build(FixHintKind kind, FixContext ctx, string? authType) => kind switch
    {
        FixHintKind.CertificateUntrusted => new(kind,
            "The server's certificate is not issued by an authority this computer trusts (often a self-signed certificate).",
            $"Install a certificate from a trusted authority on the server, or {TrustChoice(ctx)}.",
            null),
        FixHintKind.CertificateNameMismatch => new(kind,
            "The server's certificate names a different computer.",
            $"Connect with the name on the certificate, or {TrustChoice(ctx)}.",
            null),
        FixHintKind.LoginFailed => new(kind,
            "The login was refused.",
            authType switch
            {
                AuthenticationTypes.SqlServer =>
                    "Check the login name and password and that the login is enabled. If the server accepts Windows sign-in only, use Windows authentication or ask the DBA to enable SQL Server and Windows authentication mode.",
                AuthenticationTypes.Windows =>
                    "Check that this Windows account has a login on the server and that it is enabled.",
                _ => "Check the login name, the authentication type, and that the login is enabled.",
            },
            null),
        FixHintKind.UntrustedDomain => new(kind,
            "The Windows account is from a domain the server does not trust.",
            "Use a SQL login, or an account from a trusted domain.",
            null),
        FixHintKind.ServerUnreachable => new(kind,
            "SQLTriage could not reach the server.",
            "Check the name and port, the firewall, and that SQL Browser runs for a named instance.",
            null),
        FixHintKind.CommandTimedOut => new(kind,
            "The query timed out. SQLTriage reached the server and the query did not finish inside its time limit.",
            ctx == FixContext.CheckQuery
                ? "The limit is Query Timeout on the Settings page. A longer limit gives the check more time and does not promise it will finish."
                : "This run sets its own limit. Try again when the server is less busy.",
            null),
        FixHintKind.DatabaseUnavailable => new(kind,
            "The database could not be opened.",
            "Leave Database as master.",
            null),
        FixHintKind.ViewServerStateDenied => new(kind,
            "The login lacks VIEW SERVER STATE.",
            "Grant VIEW SERVER STATE to the login (see the permissions page).",
            null),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "FixHints has no text for this kind."),
    };
}
