/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    // BM:SafeErrorText.Class - the one door from a handled exception to a page, a toast or task history
    /// <summary>
    /// INV-LE (lane bundle-lan-error-text, 2026-10-26). No text read from an exception (Message, ToString(), StackTrace,
    /// InnerException, GetBaseException(), Data, or the exception object formatted into a string) inside a method of a
    /// Razor component reaches a toast, a field, a property, a collection, JS interop, a callback or markup, except
    /// through THIS class. A LAN caller (a browser over HTTP) sees a FixHint when one is known, else a sentence with a
    /// log reference; the full text goes to the log once, with that reference.
    ///
    /// <para><b>Who sees the full text.</b> The desktop window, or a browser caller whose Windows sign-in PROVED local
    /// administrator (<see cref="AppUserState.IsLoopbackTrusted"/>, INV-8h; loopback alone never qualifies). No
    /// <see cref="AppUserState"/> at all means no full text (fails closed).</para>
    ///
    /// <para><b>Guards (real class names).</b> <c>ComponentExceptionTextCensusTests</c> reads the product assembly's IL
    /// and goes red when a component method reads exception text itself. <c>SafeErrorTextTests</c> pins the text rule.
    /// <c>SafeErrorTextRenderTests</c> renders a component under <see cref="HostEnvironmentInfo.Desktop"/> and
    /// <see cref="HostEnvironmentInfo.HeadlessService"/>. Toasts go through
    /// <see cref="ToastService.ShowError(string, Exception, string?, FixContext, string?, int)"/> (a circuit's own toast,
    /// composed for that circuit's host) or <see cref="ToastBroadcast.ShowError(string, Exception, string?, FixContext, string?, int)"/>
    /// (an engine toast: logged once, composed by each receiving circuit for its own host).</para>
    ///
    /// <para><b>INV-RA (lane handled-exception-text-in-results-and-api, 2026-10-27).</b> No text read from an exception
    /// inside a NON-component product method reaches a value that can reach a page, an export or an HTTP body, a
    /// persisted row (audit log, task history, check results) or an HTTP response body, except through THIS class.
    /// Text that is persisted, exported or served over HTTP is user-independent: <see cref="ForResult(Exception, ILogger?, FixContext, string?, string)"/>
    /// (a FixHint, an authored refusal, else the house sentence; the whole text goes to the log once under the
    /// reference). Rows written before this lane are never rewritten; their readers pass them through
    /// <see cref="ForPersisted"/>. Guards (real class names): <c>DataExceptionTextCensusTests</c> reads the product
    /// assembly's IL and goes red when a non-component method's exception text reaches anything but a logger, this
    /// class or a bool classifier; <c>ResultTextTests</c> pins ForResult, ForPersisted and CheckOutcome.Error.</para>
    /// </summary>
    public static class SafeErrorText
    {
        /// <summary>What a caller without full-text rights sees when no FixHint is known. {0} is the log reference.</summary>
        public const string HouseSentenceFormat = "That did not work. The SQLTriage log has the details under reference {0}.";

        /// <summary>
        /// What such a caller sees for stored failure text. {0} is the reference PHRASE its log line also names
        /// (R2-3): <see cref="RunPhrase"/>, <see cref="ServerPhrase"/> or <see cref="ChannelPhrase"/>.
        /// </summary>
        public const string StoredSentenceFormat = "That did not work. The SQLTriage log has the details under {0}.";

        /// <summary>A scheduled run: "run {id}" (ScheduledTaskEngine logs the run id with each failure).</summary>
        public static string RunPhrase(string runId) => "run " + runId;

        /// <summary>A health reading: "server {name}" (ConnectionHealthService and HealthCheckService log the server name).</summary>
        public static string ServerPhrase(string server) => "server " + server;

        /// <summary>A channel's delivery health: "channel {name}" (NotificationChannelService logs each failed channel).</summary>
        public static string ChannelPhrase(string channel) => "channel " + channel;

        /// <summary>The cap on failure text written to a store a page later renders (task history).</summary>
        public const int StoredMaxChars = 500;

        /// <summary>
        /// Invariant A (BRIEF-v3 addendum, 2026-10-26). App-owned exception types whose message is AUTHORED refusal prose,
        /// the product's own guidance, shown unchanged to EVERY caller. A type qualifies only if every construction of it
        /// in the product passes compile-time constant text (or text built only from constants), so its message can never
        /// carry a path, a server's reply or another exception's text. Only the top-level message is shown; inner
        /// exceptions are never surfaced. Guard: <c>AuthoredRefusalCensusTests</c> reads every <c>newobj</c> of these
        /// types in the product assembly and goes red when a message argument is not constant.
        /// </summary>
        internal static readonly IReadOnlyDictionary<Type, string> AuthoredRefusals = new Dictionary<Type, string>
        {
            [typeof(CredentialProtectionException)] =
                "CredentialProtector.Encrypt's refusal: says the credential could not be encrypted on this machine and that "
                + "nothing was saved; the two save surfaces and onboarding show it as the operator's next step (2 throw sites, "
                + "both constant: a literal and CauseOf's fixed sentences)",
            [typeof(AlertQueryUnderLoadException)] =
                "AlertQueryBudget's 'cannot evaluate under load' (lane handled-exception-text-in-results-and-api, F16): the one "
                + "wording an alert-evaluation failure shows for a busy server. Its only constructor takes no string: the message is "
                + "AlertQueryBudget.DescribeUnderLoad(int, int?), literals and two integers, so it can carry no driver text",
            // ── Build round 2 (INV-AUTH, 2026-10-27): product refusals the phase-A build had turned into the house sentence.
            // Each message is now constant text; any measured fact (a path, an id, a count) went to the log
            // (AuthoredRefusalException.LogDetail, or the Error line written just before the throw).
            [typeof(SQLTriage.Data.KeyAsideRefusedException)] =
                "KeyAsideLifecycle's refusal to overwrite a key it could not preserve or prove (CredentialProtector, "
                + "SqliteCipherHelper, SeatRegister; 6 throw sites): the path-free sentence built from each site's constant "
                + "at-stake clause and the measured obstruction (an enum); the path and the reason are logged at Error first",
            [typeof(SQLTriage.Data.Parser.SourceParseException)] =
                "the corpus parser's rule that refused a check (a skipped check's reason, the LoadError banner); the file, "
                + "the check id and anything read from the file are LogDetail",
            [typeof(SQLTriage.Data.Services.Licensing.LicenceKeyShapeException)] =
                "the licence card's 'not a 24-word phrase and not a Base-64 key': no string parameter, literals and the "
                + "pasted key's word COUNT only",
            [typeof(SQLTriage.Data.Services.PlanProbe.PlanParseException)] =
                "the plan probe's 'plan not parseable' reason (a check result); the XML parser's message is the inner "
                + "exception and the root name is LogDetail",
            [typeof(SQLTriage.Data.Services.FixText.OffenderContract.OffenderFormatException)] =
                "an offender element's broken rule (the fix-text gap of a check result), naming the attribute: the name is "
                + "a literal at every reader (round 3, followed through the private helpers by the census); the server's "
                + "value is LogDetail",
            // ── Build round 3 (INV-AUTH, 2026-10-27): the sites round 2's sweep missed; ComposedProductThrowCensusTests
            // now finds every constant-text throw that reaches a composer, so the set is read from the code.
            [typeof(SQLTriage.Data.Findings.FindingObjectRefusedException)] =
                "FindingObject's constructor refusal (the v1 row reader's reason a row is unreadable: no identity, no kind, "
                + "no measure, no reason); four literals, an ArgumentException still",
            [typeof(AuthoredInvalidOperationException)] =
                "a product sentence where the product threw a plain InvalidOperationException with constant text (a channel's "
                + "'SMTP host is not configured.', 'This server is no longer a configured server.'); an "
                + "InvalidOperationException still; a measured fact is LogDetail",
            [typeof(ChannelHttpStatusException)] =
                "a Graph call's error status ('Graph API returned 500', 'Token request failed 500'): the remote body was "
                + "already reduced to its status (R2-2) and goes to the log; no string parameter, a literal and the number",
            // ── Build round 4 (INV-AUTH, 2026-10-28): the GUIDANCE sentences ComposedProductThrowCensusTests found in framework
            // ArgumentException / FormatException / InvalidDataException throws (ruling R17: a person must act on it). Each
            // type derives from the framework type it replaces, so every catch of that type still matches; the framework
            // types themselves are never registered, because other code throws them with outside text.
            [typeof(AuthoredArgumentException)] =
                "a required input a person typed or picked is missing or mistyped ('A reason is required to accept a finding.', "
                + "'Passphrase must not be empty.', 'Checksum mismatch: phrase corrupt or mistyped.'); an ArgumentException "
                + "still, ParamName kept; a measured fact (a word count) is LogDetail",
            [typeof(AuthoredFormatException)] =
                "the credential-import file the operator picked is not a .lmcreds bundle ('Missing salt in .lmcreds file.'); "
                + "a FormatException still; the JSON parser's own message stays in a plain FormatException, never shown",
            // ── Lane bundle-operator-error-text M4 (2026-11-14, critic C17): edition guidance thrown as NotSupportedException.
            // Fenced like its two throw sites (each compiles only in an edition that leaves its report out), so a profile
            // that builds neither has no construction for AuthoredRefusalCensusTests to require.
#if SQLT_NO_REPORT_HADR_POSTURE || SQLT_NO_REPORT_EXEC_BRIEFING
            [typeof(AuthoredNotSupportedException)] =
                "this edition does not include a feature ('Executive report generation is not included in this edition.', "
                + "'The HA/DR & Backup Posture report is not included in this edition.'); a NotSupportedException still; a "
                + "measured fact is LogDetail",
#endif
#if !SQLT_NO_DEVTOOLS
            [typeof(SodBaselineFileRefusedException)] =
                "the SoD page's configured baseline file is empty or holds no baseline document; derives from Exception "
                + "(InvalidDataException is sealed; every caller catches Exception); fenced like the AccessSurface folder it lives in",
#endif
#if !SQLT_NO_PREMIUM
            [typeof(ServerConfigScriptRefusedException)] =
                "the server-configuration change script's refusal to run (apply/preview results): constant text, or literals "
                + "and the two SET counts",
#endif
#if !SQLT_NO_PORTAL
            [typeof(SQLTriage.Data.Services.Portal.Export.ClientKeyUnreadableException)] =
                "/export-pack's drift alert, refused run and refused rotation: the export key will not unwrap or its record "
                + "is unusable; path, lane and fingerprints are LogDetail",
            [typeof(SQLTriage.Data.Services.Portal.Export.ExportKeyRefusedException)] =
                "a key-custody rule refusing a rotation, a force rotation, an archive or a set-aside; lane, path and "
                + "fingerprint are LogDetail",
            [typeof(SQLTriage.Data.Services.Portal.Export.ExportPackRefusedException)] =
                "the manifest seam's reason an export cannot start (no connection, no server, no manifest script); the "
                + "paths looked at are LogDetail",
            [typeof(SQLTriage.Data.Services.Portal.Export.ExportGateException)] =
                "the export run gate's fail-closed refusal (vacuity, completeness, key shape, header drift); dataset ids, "
                + "counts, a source file's name and header and a key's measured shape are LogDetail",
#endif
        };

        /// <summary>True when <paramref name="ex"/>'s own message is authored refusal prose (<see cref="AuthoredRefusals"/>).</summary>
        internal static bool IsAuthoredRefusal(Exception ex) => AuthoredRefusals.ContainsKey(ex.GetType());

        /// <summary>
        /// True when this caller may read raw failure text: the desktop window, or a proved local administrator.
        /// Fails closed on a null state.
        /// </summary>
        public static bool ShowsFullText(AppUserState? user)
            => user is not null && (!user.IsBrowserHostedCaller || user.IsLoopbackTrusted);

        /// <summary>A short log reference, the same shape as MainLayout.TrackError's.</summary>
        public static string NewReference() => Guid.NewGuid().ToString("N")[..8];

        /// <summary>
        /// The text a page may show for a handled exception, logged once with its reference. FixHint first for every
        /// caller (a connection failure always gets its fix); else the redacted message for a full-text caller, else
        /// the house sentence with the reference.
        /// </summary>
        public static string For(Exception ex, AppUserState? user, ILogger? log,
            FixContext ctx = FixContext.CheckRun, string? authType = null, [CallerMemberName] string member = "")
            => Compose(ex, ShowsFullText(user), log, ctx, authType, member, out _);

        /// <summary>As <see cref="For"/>, also handing back the log reference.</summary>
        public static string For(Exception ex, AppUserState? user, ILogger? log, out string reference,
            FixContext ctx = FixContext.CheckRun, string? authType = null, [CallerMemberName] string member = "")
            => Compose(ex, ShowsFullText(user), log, ctx, authType, member, out reference);

        /// <summary>
        /// INV-RA P2 (lane handled-exception-text-in-results-and-api, stage 2). Text written into a PROCESS-SHARED or
        /// transient value that only PAGES read (a service's LastError, a probe's gap list, a licence card's outcome, a
        /// corpus-load banner, and since lane bundle-operator-error-text M5 the text a COMPONENT writes into a singleton
        /// every circuit reads: QuickCheckStateService, ReportBundleService). A singleton runs outside any circuit, and
        /// the same instance is later handed to the browser container, so text written before that hand-over would reach
        /// a LAN caller: such a store NEVER carries full text, whoever wrote it (fix round 1, gate1 G1-F3, deleted the
        /// process-wide desktop flag; M5 deleted the toast overload and the one-way browser mark it read, because text a
        /// desktop circuit wrote BEFORE the mark kept full text and a LAN circuit read it after). The FixHint or the house
        /// sentence, exactly as <see cref="ForResult(Exception, ILogger?, FixContext, string?, string)"/>; the desktop
        /// finds the full text in its log under the reference (to Serilog when <paramref name="log"/> is null).
        /// Guards: <c>DataExceptionTextCensusTests</c> (a raw read is an offender); <c>SharedStoreTextTests</c> and
        /// <c>SharedStoreBeforeMarkTests</c> pin that the text is never the full message and that no overload reads a
        /// circuit's full-text flag.
        /// </summary>
        public static string ForSharedStore(Exception ex, ILogger? log, FixContext ctx = FixContext.CheckRun,
            string? authType = null, [CallerMemberName] string member = "")
        {
            var text = Compose(ex, fullText: false, log, ctx, authType, member, out var reference);
            if (log is null)
                Serilog.Log.Warning("[{Member}] Handled error, reference {Reference}: {Error}", member, reference, SasRedactor.Redact(ex.ToString()));
            return text;
        }

        /// <summary>
        /// The DETAIL beside a FixHint the caller already shows (Servers' "(Details: ...)"): the redacted message for a
        /// full-text caller, else the house sentence with the reference. No FixHint here, so the hint is not said twice.
        /// </summary>
        public static string DetailFor(Exception ex, AppUserState? user, ILogger? log, [CallerMemberName] string member = "")
        {
            var reference = NewReference();
            log?.LogWarning("[{Member}] Handled error, reference {Reference}: {Error}", member, reference, SasRedactor.Redact(ex.ToString()));
            if (IsAuthoredRefusal(ex)) return ex.Message;
            return ShowsFullText(user) ? SasRedactor.Redact(ex.Message) ?? string.Empty : string.Format(HouseSentenceFormat, reference);
        }

        /// <summary>
        /// For an error raised by a batch the CALLER typed (query editor, panel test query, check validator, script
        /// editor, a custom alert predicate test): a SqlException of class 11-16 is the caller's own mistake and is
        /// shown to every caller as "SQL error {Number}: {Message}". Anything else goes through <see cref="For"/>, so a
        /// connection failure still gets its FixHint.
        /// </summary>
        public static string ForOwnQuery(Exception ex, AppUserState? user, ILogger? log,
            FixContext ctx = FixContext.CheckRun, string? authType = null, [CallerMemberName] string member = "")
        {
            if (ex is SqlException sql && sql.Class is >= 11 and <= 16 && FixHints.For(ex, ctx, authType) is null)
            {
                log?.LogInformation("[{Member}] The caller's own batch failed: SQL error {Number}", member, sql.Number);
                return $"SQL error {sql.Number}: {SasRedactor.Redact(sql.Message)}";
            }
            return For(ex, user, log, ctx, authType, member);
        }

        /// <summary>
        /// Stored failure text a page renders from a run history: in full for a full-text caller, else the house
        /// sentence naming the run, so the caller can quote it and the operator can find the log line.
        /// </summary>
        public static string ForStored(string? storedText, AppUserState? user, string referencePhrase)
        {
            if (string.IsNullOrEmpty(storedText)) return string.Empty;
            return ShowsFullText(user) ? storedText : string.Format(StoredSentenceFormat, referencePhrase);
        }

        /// <summary>
        /// Failure text about to be WRITTEN to a store a page renders later (task history): SAS-redacted and capped at
        /// <see cref="StoredMaxChars"/>. The page still renders it through <see cref="ForStored"/>.
        /// </summary>
        public static string? ToStore(string? text)
        {
            if (text is null) return null;
            var s = (SasRedactor.Redact(text) ?? string.Empty).Trim();
            return s.Length <= StoredMaxChars ? s : s.Substring(0, StoredMaxChars - 3).TrimEnd() + "...";
        }

        // ── INV-RA: persisted, exported and HTTP text (lane handled-exception-text-in-results-and-api) ─────────────

        /// <summary>
        /// The text a RESULT may carry for a handled exception when that result can be persisted, exported or served over
        /// HTTP: the same for every caller (never the full text, even for the desktop window, because the row outlives
        /// the caller). A FixHint sentence, an authored refusal, else the house sentence with a log reference. The whole
        /// exception, SAS-redacted, is logged once under that reference: to <paramref name="log"/>, or to Serilog when
        /// it is null. The one composer behind it is <see cref="Compose"/>.
        /// </summary>
        public static string ForResult(Exception ex, ILogger? log, FixContext ctx = FixContext.CheckRun, string? authType = null,
            [CallerMemberName] string member = "")
            => ForResult(ex, log, out _, ctx, authType, member);

        /// <summary>As <see cref="ForResult(Exception, ILogger?, FixContext, string?, string)"/>, also handing back the log reference.</summary>
        public static string ForResult(Exception ex, ILogger? log, out string reference, FixContext ctx = FixContext.CheckRun,
            string? authType = null, [CallerMemberName] string member = "")
        {
            var text = Compose(ex, fullText: false, log, ctx, authType, member, out reference);
            if (log is null)
                Serilog.Log.Warning("[{Member}] Handled error, reference {Reference}: {Error}", member, reference, SasRedactor.Redact(ex.ToString()));
            return text;
        }

        /// <summary>
        /// What a CLIENT export (portal pack, CLI CSV, script-run CSVs, assessment CSV,
        /// PDFs) says for stored failure text: the FixHint sentence or the house sentence with a log reference, passed
        /// unchanged, and anything else (a row written before this lane) as the stored sentence. The ONE place the
        /// choice lives: every export writer calls this. Option B (driver text, redacted and capped) or C (an
        /// operator-only appendix) would change this method only.
        /// </summary>
        public static string? ForExport(string? storedText, string phrase) => ForPersisted(storedText, phrase);

        /// <summary>
        /// Adrian Q1 ruled A 2026-10-27. A check result's MESSAGE in an export: an errored row (ErrorMessage set) carries the
        /// failure text in Message too (CheckOutcome.Error writes "Error: " + the same text), so it goes through
        /// <see cref="ForExport"/>; any other row's message is the check's own and passes unchanged.
        /// </summary>
        public static string? ForExportMessage(string? message, string? errorMessage, string phrase)
            => errorMessage is null ? message : ForExport(message, phrase);

        /// <summary>
        /// Failure text READ BACK from a store (check results, run files, governance history) on its way to an export or
        /// an HTTP body. A row written by this build carries composed text and passes unchanged; a row written before
        /// it may carry a driver's raw message, and is replaced by the stored sentence naming <paramref name="phrase"/>.
        /// The test is an EXACT match against the closed set the composer can produce (<see cref="IsComposed"/>): the
        /// house sentence with an 8-hex reference, a FixHints catalogue sentence, a constant CheckOutcome sentence, each
        /// also behind CheckOutcome's "Error: " prefix. Anything else fails closed. No substring or "looks like" test.
        /// </summary>
        public static string? ForPersisted(string? text, string phrase)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return IsComposed(text) ? text : string.Format(StoredSentenceFormat, phrase);
        }

        /// <summary>A check result: "check {id}" (CheckOutcome.Error logs the check id with each failure).</summary>
        public static string CheckPhrase(string? checkId) => "check " + checkId;

        /// <summary>True when <paramref name="text"/> is exactly a member of the closed set <see cref="ForPersisted"/> passes.</summary>
        internal static bool IsComposed(string? text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (IsHouseSentence(text) || ClosedSet.Value.Contains(text)) return true;
            if (text.StartsWith(CheckOutcome.ErrorPrefix, StringComparison.Ordinal))
            {
                var rest = text.Substring(CheckOutcome.ErrorPrefix.Length);
                return IsHouseSentence(rest) || ClosedSet.Value.Contains(rest);
            }
            // Stage 2 (ruling 4 kept the type prefix, STATE.md): an alert-evaluation failure reason and the HMAC-key audit
            // reason are "{TypeName}: " + a member. A type name carries no driver text; the rest must still be a member.
            var typed = TypedPrefixLength(text);
            if (typed > 0)
            {
                var rest = text.Substring(typed);
                return IsHouseSentence(rest) || ClosedSet.Value.Contains(rest);
            }
            return false;
        }

        /// <summary>
        /// The length of a leading "{TypeName}: " whose name is letters, digits and underscores only and ends in
        /// "Exception" (the shape AlertEvaluationService.DescribeEvaluationFailure writes), else 0. A character test over
        /// a fixed shape, not a "looks like" match: the remainder must still be an exact closed-set member.
        /// </summary>
        internal static int TypedPrefixLength(string text)
        {
            var colon = text.IndexOf(": ", StringComparison.Ordinal);
            if (colon < "Exception".Length) return 0;
            for (var i = 0; i < colon; i++)
            {
                var c = text[i];
                if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')) return 0;
            }
            return text.Substring(0, colon).EndsWith("Exception", StringComparison.Ordinal) ? colon + 2 : 0;
        }

        /// <summary>Exactly <see cref="HouseSentenceFormat"/> with an 8-character lower-case hex reference.</summary>
        internal static bool IsHouseSentence(string text)
        {
            var at = HouseSentenceFormat.IndexOf("{0}", StringComparison.Ordinal);
            var head = HouseSentenceFormat.Substring(0, at);
            var tail = HouseSentenceFormat.Substring(at + 3);
            if (text.Length != head.Length + 8 + tail.Length) return false;
            if (!text.StartsWith(head, StringComparison.Ordinal) || !text.EndsWith(tail, StringComparison.Ordinal)) return false;
            for (var i = head.Length; i < head.Length + 8; i++)
            {
                var c = text[i];
                if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
            }
            return true;
        }

        internal static string ExtractReferenceOrEmpty(string text)
        {
            if (IsHouseSentence(text)) return SliceHouseReference(text);
            if (text.StartsWith(CheckOutcome.ErrorPrefix, StringComparison.Ordinal))
            {
                var rest = text.Substring(CheckOutcome.ErrorPrefix.Length);
                if (IsHouseSentence(rest)) return SliceHouseReference(rest);
            }
            var typed = TypedPrefixLength(text);
            if (typed > 0)
            {
                var rest = text.Substring(typed);
                if (IsHouseSentence(rest)) return SliceHouseReference(rest);
            }
            return string.Empty;
        }

        private static string SliceHouseReference(string house)
        {
            var at = HouseSentenceFormat.IndexOf("{0}", StringComparison.Ordinal);
            return house.Substring(at, 8);
        }

        private static readonly Lazy<HashSet<string>> ClosedSet = new(() =>
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in FixHints.CatalogueSentences()) set.Add(s);
            foreach (var s in CheckOutcome.ConstantSentences) set.Add(s);
            // INV-AUTH (build round 2): the product's own alert THROW sentences, worded by number (DescribeEvaluationFailure).
            foreach (var s in AlertEvaluationService.ProductThrowSentences.Values) set.Add(s);
            return set;
        });

        /// <summary>
        /// Adrian Q2 ruled A (risk accepted) 2026-10-27 (meta
        /// non-full-text caller sees on the audit PAGE for failure text a row written BEFORE this lane stored raw, in any
        /// field of <see cref="AuditErrorFields"/>. The row is never rewritten (its HMAC signature covers the text);
        /// /api/v1/audit-log and the signed CSV/JSON export ship it verbatim so the signatures verify; only the page masks it.
        /// </summary>
        public const string AuditStoredSentence =
            "That did not work. The full text is in this audit entry, shown only in the SQLTriage desktop window.";

        /// <summary>
        /// One audit-row field some writer has stored exception text in. <see cref="Key"/> is the Details key; when the
        /// key is shared with writers that store authored text, <see cref="MarkerKey"/> (and <see cref="MarkerValue"/>,
        /// when set) is a Details entry only the exception-text writer puts on its rows. <see cref="InMessage"/>: the
        /// writer also wrote the same value into the Message sentence.
        /// </summary>
        internal readonly record struct AuditErrorField(string Key, string? MarkerKey, string? MarkerValue, bool InMessage);

        /// <summary>
        /// INVARIANT (lane handled-exception-text-in-results-and-api, ruling R6): the audit page's old-row mask is a SET,
        /// by FIELD: every field any audit writer ever stored exception text in is listed here, and nothing else masks.
        /// Enumerated 2026-10-27 from every public writer of Data/AuditLogService.cs and the generic Enqueue callers
        /// (AlertEvaluationService, ServerCircuitBreakerService), with each caller's text traced to its source:
        /// <list type="bullet">
        /// <item>Details["Error"], also in Message: the errorMessage parameter of LogConnectionAttempt, LogScriptExecution,
        /// LogRemediationApplied, LogDdlCompleted (DdlJournal.RecordOutcomeAsync), LogRemediationRolledBack, LogDeployment,
        /// LogQueryExecution, LogExportOperation, LogComplianceReportExported, LogReportBundle.</item>
        /// <item>Details["Reason"] of an alert-evaluation failure row (Category = AlertEvaluationFailure), also in Message.</item>
        /// <item>Details["Reason"] of the HMAC-key replacement row (LogHmacKeyReplaced; "{Type}: " + the exception's
        /// message before this lane), NOT in Message.</item>
        /// </list>
        /// Not listed, traced to authored text: LogDdlBlocked and LogAnchorReceiptRejected Reason (guard and countersign
        /// verifier sentences), Log*Blocked BlockReason, LogRemediationVerifyResolved Details (DeferredVerifyPlan
        /// sentences), the anchor-indeterminate Message (exception TYPE name only). Pinned per field by ResultTextTests
        /// (A_lan_caller_reads_an_old_audit_row_with_its_error_masked_in_the_message_and_the_details,
        /// A_lan_caller_reads_an_old_hmac_key_row_with_its_reason_masked_and_its_message_intact) and SharedStoreTextTests
        /// (A_typed_eval_failure_reason_is_a_closed_set_member_and_raw_text_behind_a_type_is_not).
        /// </summary>
        internal static readonly AuditErrorField[] AuditErrorFields =
        {
            new("Error", null, null, InMessage: true),
            new("Reason", "Category", AlertEvaluationService.EvalFailureAuditCategory, InMessage: true),
            new("Reason", AuditLogService.HmacKeyReplacedRowMarker, null, InMessage: false),
        };

        /// <summary>The <see cref="AuditErrorFields"/> entry a Details key of this row is, or null.</summary>
        internal static AuditErrorField? AuditErrorFieldOf(string key, IReadOnlyDictionary<string, string>? details)
        {
            foreach (var f in AuditErrorFields)
            {
                if (f.Key != key) continue;
                if (f.MarkerKey is null) return f;
                if (details is null || !details.TryGetValue(f.MarkerKey, out var marker)) continue;
                if (f.MarkerValue is null || marker == f.MarkerValue) return f;
            }
            return null;
        }

        /// <summary>True when a Details key of this row is one of <see cref="AuditErrorFields"/>.</summary>
        internal static bool IsAuditErrorKey(string key, IReadOnlyDictionary<string, string>? details)
            => AuditErrorFieldOf(key, details) is not null;

        /// <summary>Adrian Q2 ruled A (risk accepted) 2026-10-27. One Details value of an audit row as the audit PAGE shows it.</summary>
        public static string ForStoredAuditDetail(string key, string? value, IReadOnlyDictionary<string, string>? details, AppUserState? user)
        {
            if (string.IsNullOrEmpty(value) || ShowsFullText(user) || !IsAuditErrorKey(key, details) || IsComposed(value))
                return value ?? string.Empty;
            return AuditStoredSentence;
        }

        /// <summary>
        /// Adrian Q2 ruled A (risk accepted) 2026-10-27. An audit row's Message as the audit PAGE shows it: for a
        /// non-full-text caller, every raw error value the row stores in a field its writer also wrote into the Message
        /// (<see cref="AuditErrorField.InMessage"/>, not a member of the closed set) is replaced inside the sentence by
        /// <see cref="AuditStoredSentence"/>; when the sentence does not contain it verbatim, the whole Message is (fails
        /// closed). A field whose writer never put it in the Message (the HMAC-key reason) leaves the Message alone.
        /// </summary>
        public static string ForStoredAuditMessage(string? message, IReadOnlyDictionary<string, string>? details, AppUserState? user)
        {
            var shown = message ?? string.Empty;
            if (ShowsFullText(user) || details is null) return shown;
            foreach (var kv in details)
            {
                if (string.IsNullOrEmpty(kv.Value) || IsComposed(kv.Value)) continue;
                var field = AuditErrorFieldOf(kv.Key, details);
                if (field is null || !field.Value.InMessage) continue;
                if (!shown.Contains(kv.Value, StringComparison.Ordinal)) return AuditStoredSentence;
                shown = shown.Replace(kv.Value, AuditStoredSentence, StringComparison.Ordinal);
            }
            return shown;
        }

        /// <summary>The one composer; also used by <see cref="ToastService"/>.</summary>
        internal static string Compose(Exception ex, bool fullText, ILogger? log, FixContext ctx, string? authType,
            string member, out string reference)
        {
            reference = NewReference();
            // The exception OBJECT is never handed to ILogger: its message can carry a SAS-bearing URI (INV-U6-3). The
            // log gets the whole text (type, message, stack, inner exceptions) with SAS signatures redacted.
            log?.LogWarning("[{Member}] Handled error, reference {Reference}: {Error}", member, reference, SasRedactor.Redact(ex.ToString()));
            return ComposeFor(ex, fullText, ctx, authType, reference);
        }

        /// <summary>
        /// The text half of <see cref="Compose"/>, for a failure ALREADY logged under <paramref name="reference"/>. A
        /// broadcast toast is logged once by <see cref="ToastBroadcast"/> and composed by each receiving circuit for its
        /// own host (<see cref="ToastFailure.TextFor"/>), so the rule lives here once and the log line is not repeated.
        /// </summary>
        internal static string ComposeFor(Exception ex, bool fullText, FixContext ctx, string? authType, string reference)
        {
            if (IsAuthoredRefusal(ex)) return ex.Message;
            var hint = FixHints.For(ex, ctx, authType);
            if (hint is not null) return hint.WhatHappened + " " + hint.TheFix;
            if (fullText) return SasRedactor.Redact(ex.Message) ?? string.Empty;
            return string.Format(HouseSentenceFormat, reference);
        }

        /// <summary>The same rule for failure TEXT that did not come from an exception object (a channel's detail).</summary>
        // ComposeText idempotence guard: AlreadyComposedToastDetailTests
        internal static string ComposeText(string? text, bool fullText, ILogger? log, string member, out string reference)
        {
            if (!string.IsNullOrEmpty(text) && IsComposed(text))
            {
                reference = ExtractReferenceOrEmpty(text);
                // K6 (W2-11): the sentence is already composed, so it is not composed (or referenced) again. It is
                // still a failure passing through here, and a caller that did not log it upstream would leave no
                // line at all: so one Debug line, with the reference the sentence already carries.
                log?.LogDebug("[{Member}] Already-composed failure text passed through, reference {Reference}: {Detail}",
                    member, reference.Length == 0 ? "(none)" : reference, SasRedactor.Redact(text));
                return text!;
            }
            reference = NewReference();
            log?.LogWarning("[{Member}] Handled failure, reference {Reference}: {Detail}", member, reference, SasRedactor.Redact(text));
            return ComposeTextFor(text, fullText, reference);
        }

        /// <summary>The text half of <see cref="ComposeText"/>, for failure text ALREADY logged under <paramref name="reference"/>.</summary>
        internal static string ComposeTextFor(string? text, bool fullText, string reference)
        {
            if (!string.IsNullOrEmpty(text) && IsComposed(text)) return text!;
            return fullText ? SasRedactor.Redact(text) ?? string.Empty : string.Format(HouseSentenceFormat, reference);
        }
    }
}
