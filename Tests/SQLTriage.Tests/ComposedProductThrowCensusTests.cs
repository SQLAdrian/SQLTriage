/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-AUTH census (lane handled-exception-text-in-results-and-api, build round 3, 2026-10-27) ───────────────────
//
// INV-AUTH: a sentence the PRODUCT itself wrote from constants (a refusal, guidance, a status reduced to its number)
// reaches every caller unchanged. The lane's composers (SafeErrorText) show the house sentence for any exception that is
// not a FixHint and not a type registered in SafeErrorText.AuthoredRefusals, so a product sentence thrown in a plain
// InvalidOperationException is LOST on the way. Build round 2 restored such sites one by one and missed a whole set,
// because nothing read the SET from the code. This census reads it.
//
// THE RULE. Every product `throw new X(<text>)` where
//   (a) the text is CONSTANT or INTEGER-BUILT: ldstr, ldnull, string.Concat of such, a constant-valued method
//       (AuthoredRefusalCensusTests.IsConstantValued), ToString() of a primitive or enum, string.Format over a constant
//       format and boxed primitives, or a DefaultInterpolatedStringHandler whose holes are primitives/enums and whose
//       literals are literals (the handler built either way the compiler emits it: `ldloca; call .ctor` or
//       `newobj .ctor; stloc`, build round 4); for an app-owned X with no string parameter at all, its constructor
//       builds the text;
//   (b) X is not registered in SafeErrorText.AuthoredRefusals (exact type, the composer's own test);
//   (c) the exception can reach a COMPOSER call: the throw sits in the try region of a catch whose handler calls a
//       composer, or in a product method called (call/callvirt/newobj/ldftn) from such a try region, followed to
//       MaxCalleeDepth levels;
// is either moved to a registered type (it then leaves this census) or LISTED below with its reason. A new one is red,
// and a listed one the census no longer finds is red too (stale). STALENESS IS ASSERTED IN THE FULL PROFILE ONLY (build
// round 4): a community build compiles out the Portal and AccessSurface code and pages, so a listed site can be absent
// or unreached there without being stale; the community run prints those keys instead. The unlisted check is the same
// in every profile.
//
// THE LIST (ruling R17, build round 4): a GUIDANCE sentence (a person must act on it) is never listed; it is thrown as a
// registered authored type. Only INTERNAL sentences (a programmer guard or invariant, where the house sentence and its
// log reference are the right outcome) are listed, each with the clause that says why no person can act on it.
//
// COMPOSERS: SafeErrorText's For / ForResult / ForSharedStore / DetailFor / ForOwnQuery / Compose, ToastService's
// ShowError / ShowWarning / ShowLoggedError / ShowLoggedWarning (Exception overloads), CheckOutcome.Error (Exception overload), and, to a fixpoint, any
// product method with an Exception parameter whose body calls a composer (a wrapper, e.g. SqlTopologyProbe
// .ApplyProbeOutcome): a call of the wrapper is a composer call.
//
// STRUCTURE, over IL (CLAUDE.md generation-discipline rule 2(b)): every product method body is decoded with the shared
// decoder (I1ConfigStoreAnalyzer), catch regions come from MethodBody.ExceptionHandlingClauses, call targets are
// resolved tokens, the message argument's producer is found by the same straight-line stack walk as
// AuthoredRefusalCensusTests.Producer. An async or iterator method's body is its state machine's MoveNext. An abstract,
// virtual or interface target is followed to every product override or implementation.
//
// ANCHORING. A composer call inside a catch handler anchors to THAT catch's try region and type. A composer call outside
// any handler (the compiler moves a catch body that awaits out of the handler; a wrapper's caller composes after the try)
// anchors to every catch of its method whose handler does not hand the exception to an async builder (SetException); a
// closure with no catch anchors to its owner method's catches. Over-reports, never under, on these.
//
// ABSORBED, not followed: a throw inside a try whose catch catches it and whose handler neither throws, rethrows nor
// calls SetException (other than the anchoring catch itself), and a callee call inside such a catch-all.
//
// EXCLUDED BY TYPE (GuardTypes, each with its reason): programming-error guards and cancellations, never written for a
// person: ArgumentNullException, ArgumentOutOfRangeException, ObjectDisposedException, NotImplementedException,
// OperationCanceledException, TaskCanceledException.
//
// DECLARED BLIND SPOTS (what the IL walk does not see):
//   * a DELEGATE passed to a callee and invoked there (ServerConfigRunState.LoadOperatorsAsync runs the page's lambda):
//     the lambda's own throws are reached only when its ldftn sits in the anchoring try region;
//   * an exception STORED and composed later from a field or a task (task.Exception), not a catch;
//   * a callee deeper than MaxCalleeDepth;
//   * a message built through a branch (a ternary inside the hole): the straight-line walk fails closed to "not
//     constant", so such a site is NOT reported (the one direction this census can under-report);
//   * an exception created and handed on without a throw (TaskCompletionSource.SetException).
// The composer calls the census could not anchor at all are PRINTED (UNANCHORED lines), not asserted.
//
// THE NON-CONSTANT FACT (lane bundle-operator-error-text M4, critic C9, 2026-11-14). The same walk (reach, anchoring,
// absorption, GuardTypes, the profile rule) also reports every reached throw of a PLAIN framework type
// (PlainTypes: Exception, InvalidOperationException, ArgumentException, NotSupportedException) whose message is NOT
// constant: a sentence with a hole (a server name, a path, a count) or text from outside the product. Its message
// reaches the caller as the house sentence. A GUIDANCE sentence (it tells an operator what is wrong with their input,
// configuration, server, edition or file, or what to do) is MOVED: thrown as a registered authored type
// (AuthoredInvalidOperationException, AuthoredArgumentException, AuthoredNotSupportedException) with CONSTANT words, the
// hole replaced by a constant noun phrase and its value in LogDetail (rulings R2, C8). Everything else is listed in
// ListedNonConstant with the reason no person can act on it (internal rows only, ruling R17). Key: "Owner.Method | Type |
// <first literal fragment of the message>" (empty when the message has no literal: outside text). Both ways; stale
// entries asserted in the full profile only, as above. Blind spots as above, plus: a plain throw the walk does not reach
// (a declared blind spot) is found by reading, not here.
//
// Pins no number: every assertion is a presence or an emptiness (its [PinsNoProductNumber] mark says so, read by ProductCountGuardCensusTests).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    // Build round 3 of the same lane (INV-AUTH): the IL census of constant product sentences that reach a composer.
    [PinsNoProductNumber("pins no number: asserts EMPTINESSES (constant-text throws reaching a composer that are neither registered nor listed; "
        + "listed sites no longer found) and PRESENCES (composer calls are anchored, the channel sends among them; each "
        + "specimen is flagged or clean as written); the hits and unanchored calls it prints are information.")]
    public sealed class ComposedProductThrowCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ComposedProductThrowCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>How many call levels below the anchoring method the walk follows.</summary>
        internal const int MaxCalleeDepth = 3;

        /// <summary>Programming-error guards and cancellations: never a sentence written for a person.</summary>
        internal static readonly HashSet<Type> GuardTypes = new()
        {
            typeof(ArgumentNullException), typeof(ArgumentOutOfRangeException), typeof(ObjectDisposedException),
            typeof(NotImplementedException), typeof(OperationCanceledException), typeof(TaskCanceledException),
        };

        /// <summary>
        /// Every product constant-text throw that reaches a composer and is NOT moved to a registered type, by key
        /// ("Owner.Method | Type | text"), with the reason it stays as it is.
        /// </summary>
        internal static readonly Dictionary<string, string> Listed = new(StringComparer.Ordinal)
        {
            ["SQLTriage.Data.Services.AcceptedFindingsService.Accept | ArgumentException | Check id is required."] =
                "internal guard: the house sentence and log reference are correct here; the page passes the check id "
                + "from the selected result, so no person types it (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.AcceptedFindingsService.Accept | ArgumentException | Server name is "
                + "required."] =
                "internal guard: the house sentence and log reference are correct here; the page passes the server "
                + "name from the selected result, so no person types it (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.AzureBlobExportService.UploadViaAzCopyAsync | InvalidOperationException | "
                + "Failed to start AzCopy process"] =
                "internal guard: the house sentence and log reference are correct here; Process.Start returns null "
                + "only when it reuses a running process, which UseShellExecute=false never does; no setting the "
                + "operator controls changes it (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.ChangeItemService.LogChange | ArgumentException | Check id is required."] =
                "internal guard: the house sentence and log reference are correct here; the caller passes the check "
                + "id from the result row, so no person types it (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.ChangeItemService.LogChange | ArgumentException | Server name is required."] =
                "internal guard: the house sentence and log reference are correct here; the caller passes the server "
                + "name from the result row, so no person types it (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.GovernanceHistoryService.ApplyStoredOffenders | JsonException | the row is "
                + "null"] =
                "internal guard: the house sentence and log reference are correct here; a stored governance row "
                + "deserialised to null is a store invariant; the operator cannot edit the row",
            ["SQLTriage.Data.Services.IndexAnalysisService.AddMissingIndexColumn | InvalidDataException | A "
                + "missing-index column came back with an unknown usage."] =
                "internal guard: the house sentence and log reference are correct here; a missing-index column row "
                + "the product cannot place (shape row A18): the read counts as failed, no CREATE is offered, "
                + "and the sentence goes to the log; the person cannot act on a DMV row",
            ["SQLTriage.Data.Services.IndexAnalysisService.AddMissingIndexColumn | InvalidDataException | A "
                + "missing-index column came back with no name."] =
                "internal guard: the house sentence and log reference are correct here; a missing-index column row "
                + "the product cannot place (shape row A18): the read counts as failed, no CREATE is offered, "
                + "and the sentence goes to the log; the person cannot act on a DMV row",
            ["SQLTriage.Data.Services.InteractiveAppAdmission.UseSqlTriageAdmission | InvalidOperationException | "
                + "UseSqlTriageHostOrigin must be installed before UseSqlTriageAdmission. Call "
                + "app.UseSqlTriageFrontDoor(rbac) first. It installs the raw-Host allow-list ahead of the admission "
                + "boundary. Without it, a DNS-rebinding request arriving on loopback with a foreign Host header is "
                + "admitted by the loopback exemption, which is the hatch the Host check exists to close."] =
                "internal guard: the house sentence and log reference are correct here; a host wiring order "
                + "(UseSqlTriageFrontDoor) fixed at start-up in code; no operator setting changes it",
            ["SQLTriage.Data.Services.Licensing.Crypto.AadBuilder.Build | ArgumentException | clientName is "
                + "required"] =
                "internal guard: the house sentence and log reference are correct here; the AAD builder's argument "
                + "guard; the licence code passes the client name, no person types it here",
            ["SQLTriage.Data.Services.Licensing.Crypto.AadBuilder.Build | ArgumentException | clientName must not "
                + "contain '{n}'"] =
                "internal guard: the house sentence and log reference are correct here; the AAD builder's separator "
                + "guard; the file is a VERBATIM mirror of the corpus encryptor's AadBuilder (its header: any change "
                + "must land in both repos at once), and a typed customer name holding the separator can never match a "
                + "vendor-minted licence, whose builder refuses it too (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Licensing.Crypto.AadBuilder.Build | ArgumentException | tier is required"] =
                "internal guard: the house sentence and log reference are correct here; the AAD builder's argument "
                + "guard; the tier is the product's own enum text",
            ["SQLTriage.Data.Services.Licensing.Crypto.AadBuilder.Build | ArgumentException | tier must not "
                + "contain '{n}'"] =
                "internal guard: the house sentence and log reference are correct here; the AAD builder's separator "
                + "guard; the tier is the product's own enum text",
            ["SQLTriage.Data.Services.Licensing.Crypto.VerifiedBundle.Open | InvalidDataException | A {n} envelope "
                + "is not a bundle, so it is refused."] =
                "internal guard: the house sentence and log reference are correct here; a verified envelope of the "
                + "wrong kind; TryOpenVerified already chose the kind, and LicenseService catches InvalidDataException "
                + "by type, so the type must stay (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Licensing.Crypto.VerifiedBundle.Open | InvalidDataException | The bundle "
                + "decrypted to no manifest."] =
                "internal guard: the house sentence and log reference are correct here; a vendor-signed bundle whose "
                + "decrypt returned no manifest; nothing the operator controls fixes it, and LicenseService catches "
                + "InvalidDataException by type (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Licensing.Crypto.VerifiedBundle.Open | InvalidDataException | The bundle's "
                + "manifest has no readable createdUtc, so it is refused."] =
                "internal guard: the house sentence and log reference are correct here; a vendor-signed manifest with "
                + "no readable createdUtc; a vendor defect, not an operator input, and LicenseService catches "
                + "InvalidDataException by type (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Licensing.UserSettingsLicenseExtensions.SaveLicense | ArgumentException | "
                + "clientName is required"] =
                "internal guard: the house sentence and log reference are correct here; the licence store's argument "
                + "guard; the activation code passes the client name, no person types it here",
            ["SQLTriage.Data.Services.Licensing.UserSettingsLicenseExtensions.SaveLicense | ArgumentException | "
                + "dpapiWrappedKey is required"] =
                "internal guard: the house sentence and log reference are correct here; the licence store's argument "
                + "guard; the DPAPI-wrapped key is computed by the product",
            ["SQLTriage.Data.Services.LocalAdministratorProof.ReadTokenGroups | Win32Exception | "
                + "GetTokenInformation(TokenGroups) failed"] =
                "internal guard: the house sentence and log reference are correct here; a Win32 P/Invoke failure "
                + "reading the process token; no person can act on it",
            ["SQLTriage.Data.Services.LocalAdministratorProof.ReadTokenGroups | Win32Exception | "
                + "GetTokenInformation(TokenGroups) returned no size"] =
                "internal guard: the house sentence and log reference are correct here; a Win32 P/Invoke failure "
                + "reading the process token; no person can act on it",
            ["SQLTriage.Data.Services.Portal.Export.ClientKey..ctor | ArgumentException | Export key must be {n} "
                + "bytes; got {n}."] =
                "internal guard: the house sentence and log reference are correct here; the export key's length "
                + "invariant; the key comes from the custody store, whose own refusals (ClientKeyUnreadableException) "
                + "are registered",
            ["SQLTriage.Data.Services.Portal.Export.SpBlitzDataset.CollectAsync | SourceArtefactMissingException | "
                + "No raw sp_Blitz output was present in the app's artefact directory when this pack was built."] =
                "internal guard: the house sentence and log reference are correct here; the pack records the omission "
                + "by TYPE with the constant IExportOmissionExplanation.OperatorExplanation; the message is by design "
                + "never shown (ExportPackModels.cs), and the degrade catch is a filter the census cannot read "
                + "(doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Portal.Export.SpBlitzDataset.CollectAsync | "
                + "UndeclaredInstanceArtefactException | Every raw sp_Blitz file in the app's artefact directory was "
                + "collected from an instance this export's manifest does not declare, so none of them is this export's "
                + "data. Omitting the dataset."] =
                "internal guard: the house sentence and log reference are correct here; as the sp_Blitz "
                + "missing-artefact row: the pack carries the constant OperatorExplanation, never this message "
                + "(doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Portal.Export.SpTriageDataset.CollectAsync | SourceArtefactMissingException "
                + "| No sp_triage output was present in the app's artefact directory when this pack was built."] =
                "internal guard: the house sentence and log reference are correct here; as the sp_Blitz "
                + "missing-artefact row: the pack carries the constant OperatorExplanation, never this message "
                + "(doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Portal.Export.SpTriageDataset.CollectAsync | "
                + "UndeclaredInstanceArtefactException | Every sp_triage file in the app's artefact directory was "
                + "collected from an instance this export's manifest does not declare, so none of them is this export's "
                + "data. Omitting the dataset."] =
                "internal guard: the house sentence and log reference are correct here; as the sp_Blitz "
                + "missing-artefact row: the pack carries the constant OperatorExplanation, never this message "
                + "(doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Portal.Tokenizer.RunAuditGate | PiiLeakException | AUDIT GATE VACUOUS: zero "
                + "seeds -- an empty gate would pass on unredacted data. Supply the identity manifest."] =
                "internal guard: the house sentence and log reference are correct here; a fail-closed PII gate: the "
                + "type must stay PiiLeakException so ExportPackBuilder aborts the run instead of degrading the "
                + "dataset, and the seed list is built by the export, not typed by a person (doubtful, STATE.md)",
            ["SQLTriage.Data.Services.Remediation.MaintenanceSolutionOpRenderer.LoadVerifiedScriptText | "
                + "InvalidOperationException | Embedded resource 'BPScripts\\01. MaintenanceSolution.sql' was not found "
                + "in the assembly manifest."] =
                "internal guard: the house sentence and log reference are correct here; an embedded resource missing "
                + "from the shipped assembly is a build defect; the operator cannot add it (doubtful, STATE.md: unlike "
                + "the BIP39 wordlist, it names no tool to run)",
            ["SQLTriage.Data.Services.ServerContextService.SelectLocked | InvalidOperationException | The instance "
                + "edge refused a grant the connection edge accepted."] =
                "internal guard: the house sentence and log reference are correct here; a two-edge selection "
                + "invariant broken inside the product; no person can act on it",
            ["SQLTriage.Data.Services.SqlTriageAuth.UseSqlTriageAuth | InvalidOperationException | "
                + "LanTransportPolicy must be installed before UseSqlTriageAuth. Call app.UseSqlTriageFrontDoor(rbac) "
                + "first - it installs the LAN transport policy (INV-8n) between the Host allow-list and admission. "
                + "Without it, a session cookie or an API key can travel over plain HTTP while HTTPS is live."] =
                "internal guard: the house sentence and log reference are correct here; a host wiring order "
                + "(UseSqlTriageFrontDoor) fixed at start-up in code; no operator setting changes it",
            // Lane bundle-u8-lan-sign-in (I3, 2c): one sign-out store per pipeline.
            ["SQLTriage.Data.Services.SqlTriageAuth.UseSqlTriageAuth | InvalidOperationException | "
                + "UseSqlTriageAuth was given an RbacService that is not the one registered in this host's services. "
                + "Register that instance with services.AddSingleton(rbac) before the app is built. Without it, a "
                + "sign-out is recorded in one store and checked in another."] =
                "internal guard: a host wiring fact fixed at start-up in code; no operator setting changes it",
            ["SQLTriage.Data.Services.SqlTriageAuth.UseSqlTriageAuth | InvalidOperationException | "
                + "UseSqlTriageAdmission must be installed before UseSqlTriageAuth. Call "
                + "app.UseSqlTriageFrontDoor(rbac) first \u2014 it installs the interactive-application boundary ahead of "
                + "static files and routing. Without it, an unauthenticated caller from any address on the network is "
                + "served the whole application."] =
                "internal guard: the house sentence and log reference are correct here; a host wiring order "
                + "(UseSqlTriageFrontDoor) fixed at start-up in code; no operator setting changes it",
            ["SQLTriage.Data.Services.WaitCategoryClassifier.IdleWaitsNotInSql | ArgumentException | a column name "
                + "is required"] =
                "internal guard: the house sentence and log reference are correct here; a SQL-builder argument guard; "
                + "every caller passes a column-name literal",
            ["SQLTriage.Data.SessionDataService.GetBlockingChainAsync | InvalidOperationException | "
                + "GetBlockingChainAsync requires a SQL Server connection."] =
                "internal guard: the house sentence and log reference are correct here; the connection factory always "
                + "returns a SqlConnection; a programmer invariant",
            ["SQLTriage.Data.Services.PageCsv.Number | ArgumentException | PageCsv.Number takes a numeric value only "
                + "(sbyte, byte, short, ushort, int, uint, long, ulong, decimal, float, double). Anything else is text for a "
                + "CSV: use PageCsv.Cell(value.ToString())."] =
                "internal guard (A1-G07): a CSV writer passed a TimeSpan, a date, a Guid or an enum where a number belongs; "
                + "a programmer error no operator can act on, so the house sentence and its log reference are right",
            ["SQLTriage.Data.SessionDataService.KillSessionAsync | InvalidOperationException | KillSession "
                + "requires a SQL Server connection"] =
                "internal guard: the house sentence and log reference are correct here; the connection factory always "
                + "returns a SqlConnection; a programmer invariant",
        };

        [Fact]
        public void Every_constant_product_sentence_that_reaches_a_composer_is_registered_or_listed()
        {
            var types = I1ConfigStoreAnalyzer.TypesOf(typeof(SafeErrorText).Assembly).Where(t => t != null).ToList();
            var result = Census.Run(types, SafeErrorText.AuthoredRefusals.Keys.ToHashSet());
            foreach (var u in result.Unanchored.OrderBy(u => u, StringComparer.Ordinal)) _out.WriteLine("UNANCHORED " + u);
            foreach (var g in result.Hits.GroupBy(h => h.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
                _out.WriteLine("HIT " + g.Key + "  <-  " + string.Join(" ; ", g.Select(h => h.Composer + " d" + h.Depth + " " + h.Path).Distinct().Take(3)));

            result.Anchors.Should().NotBeEmpty("liveness: the census must find composer calls anchored to a catch");
            result.Anchors.Should().Contain(a => a.Contains("NotificationChannelService", StringComparison.Ordinal),
                "liveness: the channel sends compose their failures in a catch");

            var keys = result.Hits.Select(h => h.Key).ToHashSet(StringComparer.Ordinal);
            var unlisted = keys.Where(k => !Listed.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var stale = Listed.Keys.Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            unlisted.Should().BeEmpty("a product sentence built from constants reaches a composer in an exception type that is "
                + "not registered, so every caller sees the house sentence instead (INV-AUTH): " + string.Join(" | ", unlisted)
                + ". WHAT TO CHECK: throw a registered type (AuthoredInvalidOperationException, or an app-owned type registered "
                + "in SafeErrorText.AuthoredRefusals), or list the site here with the reason its sentence should not reach a caller.");
            if (IsFullProfile(typeof(SafeErrorText).Assembly))
                stale.Should().BeEmpty("a listed site the census no longer finds is stale; delete its entry: " + string.Join(" | ", stale));
            else
                foreach (var k in stale) _out.WriteLine("LISTED BUT NOT FOUND IN THIS PROFILE (not asserted) " + k);
        }

        /// <summary>
        /// The full profile compiles both the Portal and the AccessSurface code (community compiles out both, buildprofile.targets);
        /// the same probe types CommunityAssemblyGatedNeedleCensusTests and EmbeddedSourceCensusTests use for AccessSurface.
        /// </summary>
        internal static bool IsFullProfile(Assembly product)
            => product.GetType("SQLTriage.Data.Services.AccessSurfaceCollector", throwOnError: false) is not null
               && product.GetType("SQLTriage.Data.Services.Portal.Tokenizer", throwOnError: false) is not null;

        /// <summary>
        /// M4 (lane bundle-operator-error-text, critic C9): every reached PLAIN-type throw whose message is NOT constant and
        /// that is not moved to a registered type, by key ("Owner.Method | Type | first literal fragment"), with the reason
        /// no person can act on it (internal rows only, ruling R17). A guidance sentence is never listed: it is moved.
        /// </summary>
        internal static readonly Dictionary<string, string> ListedNonConstant = new(StringComparer.Ordinal)
        {
            ["SQLTriage.Data.Caching.liveQueriesCacheStore.ValidateTableName | ArgumentException | Invalid cache table name: '"] =
                "internal guard: the cache table names are product constants; a name that fails the pattern is a programmer error, and the house sentence with its log reference is right",
            ["SQLTriage.Data.DiagnosticScriptRunner.AdvanceToOutputResultSetAsync | InvalidOperationException | '"] =
                "internal guard (both throws share this key): OutputResultSetIndex is SHIPPED script configuration (DarlingContractTests and PerfCheckLiveSmokeTests pin it); a run that trips it is a product defect, the run's own failure row names the script, and DiagnosticScriptRunnerStaleOutputTests reads these words (doubtful)",
            ["SQLTriage.Data.ServerConnectionManager.AddConnection | ArgumentException | Invalid connection name: "] =
                "internal guard: the connection Id is generated by the product (a GUID); a record that fails IsValidConnectionName was not typed by a person",
            ["SQLTriage.Data.ServerConnectionManager.UpdateConnection | ArgumentException | Invalid connection name: "] =
                "internal guard: the connection Id is generated by the product (a GUID); a record that fails IsValidConnectionName was not typed by a person",
            ["SQLTriage.Data.Services.AlertEvaluationService.SiteOf | InvalidOperationException | queryMode '"] =
                "internal guard: every queryMode the engine runs has a declared budget site; a missing one is a programmer invariant",
            ["SQLTriage.Data.Services.AzureBlobExportService.GetContainerClient | InvalidOperationException | "] =
                "internal on this path: the message is the product's own MarkerToken reason, and the page shows the SAME sentence through UnavailableReason before an upload starts; this throw is the defence-in-depth path. Moving it needs a typed reason (a design the brief does not give) (doubtful)",
            ["SQLTriage.Data.Services.InteractiveAppAdmission.GuardAdmittedPrefixDirectories | InvalidOperationException | The web root contains '"] =
                "internal guard: a start-up check over the web root; the shipped layout is clean (InteractiveAppAdmissionTests), only a modified install trips it, and its remedy names code (widen the boundary and update this guard) (doubtful)",
            ["SQLTriage.Data.Services.Licensing.Crypto.Bip39.EnsureLoaded | InvalidOperationException | Could not open embedded resource: "] =
                "internal guard: the embedded BIP39 wordlist missing from the shipped assembly is a build defect; the operator cannot add it",
            ["SQLTriage.Data.Services.PermissionReportText.Missing | InvalidOperationException | MonitoringLoginPermissions lists the server-level permission '"] =
                "internal guard: a permission listed in MonitoringLoginPermissions that the probe does not read is a programmer invariant",
            ["SQLTriage.Data.Services.Portal.Export.ClientKeyCustody.ValidateLaneId | ArgumentException | Invalid export key lane id '"] =
                "internal guard: the export key lane id is passed by the product, not typed by a person",
            ["SQLTriage.Data.Services.Portal.Export.DpapiKeyStore.RetiredPathFor | ArgumentException | Invalid key fingerprint '"] =
                "internal guard: the key fingerprint is machine-generated (KEYFP_ + base32); a stored record that breaks it is a store invariant",
            ["SQLTriage.Data.Services.Portal.Export.ExportUploadTarget.ContainerNameFor | ArgumentException | Invalid run token for export container: '"] =
                "internal guard: the run token is generated by the export run, not typed by a person",
            ["SQLTriage.Data.Services.Remediation.MaintenanceSolutionOpRenderer.LoadVerifiedScriptText | InvalidOperationException | Could not open embedded resource '"] =
                "internal guard: an embedded resource that will not open or fails its pinned checksum is a build or tamper defect in the shipped assembly; the operator cannot fix it (doubtful, as the listed constant sibling)",
            ["SQLTriage.Data.Services.Remediation.MaintenanceSolutionOpRenderer.LoadVerifiedScriptText | InvalidOperationException | Embedded Maintenance Solution script failed its checksum guard (expected "] =
                "internal guard: an embedded resource that will not open or fails its pinned checksum is a build or tamper defect in the shipped assembly; the operator cannot fix it (doubtful, as the listed constant sibling)",
            ["SQLTriage.Data.Services.SqlTriageAuth.RequireHostEnvironment | InvalidOperationException | Register HostEnvironmentInfo before "] =
                "internal guard: a host wiring order fixed at start-up in code; no operator setting changes it",
            ["SQLTriage.Pages.ReportBundles.GenerateAsync | InvalidOperationException | Unknown bundle type: "] =
                "internal guard: the switch's default arm; the bundle type comes from the page's own list, so an unknown one is a programmer invariant",
            ["SQLTriage.Pages.ReportBundles.GeneratePdfAsync | InvalidOperationException | Unknown bundle type: "] =
                "internal guard: the switch's default arm; the bundle type comes from the page's own list, so an unknown one is a programmer invariant",
        };

        [Fact]
        public void Every_non_constant_product_sentence_that_reaches_a_composer_is_moved_or_listed()
        {
            var types = I1ConfigStoreAnalyzer.TypesOf(typeof(SafeErrorText).Assembly).Where(t => t != null).ToList();
            var result = Census.Run(types, SafeErrorText.AuthoredRefusals.Keys.ToHashSet());
            foreach (var g in result.NonConstant.GroupBy(h => h.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
                _out.WriteLine("NONCONSTANT " + g.Key + "  <-  " + string.Join(" ; ", g.Select(h => h.Composer + " d" + h.Depth + " " + h.Path).Distinct().Take(3)));

            result.NonConstant.Should().NotBeEmpty("liveness: the walk must find plain throws with a non-constant message");
            var keys = result.NonConstant.Select(h => h.Key).ToHashSet(StringComparer.Ordinal);
            var unlisted = keys.Where(k => !ListedNonConstant.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var stale = ListedNonConstant.Keys.Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            unlisted.Should().BeEmpty("a plain-type product throw whose message is not constant reaches a composer, so every caller "
                + "sees the house sentence instead (INV-AUTH): " + string.Join(" | ", unlisted) + ". WHAT TO CHECK: if the sentence "
                + "tells an operator what is wrong or what to do, throw a registered authored type with CONSTANT words (the hole "
                + "replaced by a constant noun phrase, the value in LogDetail); else list it in ListedNonConstant with the reason "
                + "no person can act on it.");
            if (IsFullProfile(typeof(SafeErrorText).Assembly))
                stale.Should().BeEmpty("a listed site the census no longer finds is stale; delete its entry: " + string.Join(" | ", stale));
            else
                foreach (var k in stale) _out.WriteLine("LISTED BUT NOT FOUND IN THIS PROFILE (not asserted) " + k);
        }

        /// <summary>
        /// M4 behaviour (lane bundle-operator-error-text): a guidance sentence the census moved to a registered type reaches a
        /// caller UNCHANGED through the composer, and its measured value goes only to the log. TimeSeriesValueMapper's
        /// missing-column sentence, driven through the public MapPoint (a base API: on the base the plain throw composes to
        /// the house sentence, RED).
        /// </summary>
        [Fact]
        public void A_moved_guidance_throw_reaches_a_caller_unchanged_and_its_value_only_the_log()
        {
            using var table = new System.Data.DataTable();
            table.Columns.Add("SECRET_COLUMN_oet", typeof(DateTime));
            table.Rows.Add(DateTime.UtcNow);
            using var reader = table.CreateDataReader();
            reader.Read().Should().BeTrue();
            var ex = Record.Exception(() => TimeSeriesValueMapper.MapPoint(reader));
            ex.Should().NotBeNull("a TimeSeries row with no Time column is refused");
            var shown = SafeErrorText.ForResult(ex!, null);
            _out.WriteLine(shown);
            shown.Should().Be("This TimeSeries query is missing a column it needs. A TimeSeries query must return Time, Series and Value, one row per point.",
                "a guidance sentence reaches every caller unchanged (INV-AUTH), not the house sentence");
            shown.Should().NotContain("SECRET_COLUMN_oet");
            ex!.ToString().Should().Contain("SECRET_COLUMN_oet", "the measured value is LogDetail, in the log");
        }

        [Fact]
        public void Specimens_prove_the_census_flags_each_lost_sentence_and_passes_each_safe_shape()
        {
            var types = new List<Type> { typeof(ComposedThrowSpecimens) };
            types.AddRange(typeof(ComposedThrowSpecimens).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
            var result = Census.Run(types, SafeErrorText.AuthoredRefusals.Keys.ToHashSet());
            foreach (var h in result.Hits) _out.WriteLine("HIT " + h.Key + " <- " + h.Composer + " d" + h.Depth);
            foreach (var u in result.Unanchored) _out.WriteLine("UNANCHORED " + u);
            string S(string name) => typeof(ComposedThrowSpecimens).FullName + "." + name + " | ";
            var keys = result.Hits.Select(h => h.Key).ToList();

            foreach (var bad in new[] { "BadSameMethod", "ThrowsAConstant", "BadIntegerBuilt", "ThrowsBehindAnAwait", "BadThroughAWrapper" })
            {
                var prefix = S(bad);
                keys.Should().Contain(k => k.StartsWith(prefix, StringComparison.Ordinal), $"specimen {bad} loses a constant sentence to a composer");
            }
            foreach (var good in new[] { "GoodRegistered", "GoodOutsideText", "Absorbs", "GoodNoComposer", "GoodGuard" })
            {
                var prefix = S(good);
                keys.Should().NotContain(k => k.StartsWith(prefix, StringComparison.Ordinal), $"specimen {good} must stay clean");
            }
            keys.Should().Contain(k => k.Contains("Specimen API returned {n}", StringComparison.Ordinal),
                "the integer-built text is read with its hole named");

            // M4: the non-constant fact sees a plain throw with a non-integer hole and with outside text, keyed by its first
            // literal fragment, and never a constant, registered or guard throw.
            var non = result.NonConstant.Select(h => h.Key).ToList();
            foreach (var h in result.NonConstant) _out.WriteLine("NONCONSTANT " + h.Key);
            non.Should().Contain(S("BadHoleGuidance") + "InvalidOperationException | The server ", "a guidance sentence with a server-name hole");
            non.Should().Contain(S("GoodOutsideText") + "InvalidOperationException | ", "outside text has no literal fragment");
            foreach (var clean in new[] { "BadSameMethod", "GoodRegistered", "GoodGuard", "GoodAuthoredHole" })
            {
                var cleanPrefix = S(clean);
                non.Should().NotContain(k => k.StartsWith(cleanPrefix, StringComparison.Ordinal), $"specimen {clean} is not a non-constant plain throw");
            }
        }

        // ── The walk ────────────────────────────────────────────────────────────────────────────────────────────

        internal sealed record Hit(string Key, string Composer, int Depth, string Path);

        internal sealed class Result
        {
            internal readonly List<Hit> Hits = new();
            /// <summary>Reached PLAIN-type throws whose message is not constant (the M4 fact).</summary>
            internal readonly List<Hit> NonConstant = new();
            internal readonly List<string> Anchors = new();
            internal readonly List<string> Unanchored = new();
        }

        /// <summary>The detector of this census. It reads STRUCTURE: the IL of the product assembly's method bodies,
        /// reached by reflection (MethodBody.GetILAsByteArray).</summary>
        internal static class Census
        {
            private sealed class Body
            {
                internal Body(MethodBase method, List<I1ConfigStoreAnalyzer.Instr> code, IList<ExceptionHandlingClause> clauses)
                {
                    Method = method;
                    Code = code;
                    Clauses = clauses.ToList();
                    _targets = new MethodBase?[code.Count];
                    _resolved = new bool[code.Count];
                    _propagates = new bool?[Clauses.Count];
                }

                internal readonly MethodBase Method;
                internal readonly List<I1ConfigStoreAnalyzer.Instr> Code;
                internal readonly List<ExceptionHandlingClause> Clauses;
                private readonly MethodBase?[] _targets;
                private readonly bool[] _resolved;
                private readonly bool?[] _propagates;

                internal MethodBase? Target(int i)
                {
                    if (!_resolved[i])
                    {
                        _targets[i] = I1ConfigStoreAnalyzer.Resolve(Method.Module, Code[i].Token, Method);
                        _resolved[i] = true;
                    }
                    return _targets[i];
                }

                /// <summary>The handler hands the exception on: it throws, rethrows, or gives it to an async builder.</summary>
                internal bool Propagates(int c)
                {
                    if (_propagates[c] is bool known) return known;
                    var clause = Clauses[c];
                    var result = false;
                    for (var i = 0; i < Code.Count && !result; i++)
                    {
                        var x = Code[i];
                        if (!Within(x.Offset, clause.HandlerOffset, clause.HandlerLength)) continue;
                        if (x.Op == OpCodes.Throw || x.Op == OpCodes.Rethrow) result = true;
                        else if ((x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt) && Target(i) is { Name: "SetException" }) result = true;
                    }
                    _propagates[c] = result;
                    return result;
                }
            }

            private static string Key(MethodBase m) => AuthoredRefusalCensusTests.CallSites.Key(m);

            private static Type Def(Type t) => t.IsConstructedGenericType ? t.GetGenericTypeDefinition() : t;

            internal static Result Run(IReadOnlyCollection<Type> types, HashSet<Type> registered)
            {
                var result = new Result();
                var scope = new HashSet<Type>(types);
                var machines = ExceptionTextIl.Machines(types);
                var bodies = new Dictionary<string, Body?>(StringComparer.Ordinal);
                Body? BodyOf(MethodBase m)
                {
                    var target = StateMachineBody(m) ?? m;
                    var key = Key(target);
                    if (bodies.TryGetValue(key, out var b)) return b;
                    b = null;
                    try
                    {
                        var mb = target.GetMethodBody();
                        var il = mb?.GetILAsByteArray();
                        if (mb != null && il != null && il.Length > 0)
                            b = new Body(target, I1ConfigStoreAnalyzer.Decode(il), mb.ExceptionHandlingClauses);
                    }
                    catch { b = null; }
                    bodies[key] = b;
                    return b;
                }

                var all = types.SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods).ToList();
                var overrides = Overrides(types);

                // Composers: the base set, then wrappers (a product method with an Exception parameter that calls one) to a fixpoint.
                var wrappers = new HashSet<string>(StringComparer.Ordinal);
                bool IsComposerCall(MethodBase c) => IsBaseComposer(c) || wrappers.Contains(Key(c));
                bool CallsAComposer(Body b)
                {
                    for (var i = 0; i < b.Code.Count; i++)
                    {
                        var op = b.Code[i].Op;
                        if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) && b.Target(i) is { } t && IsComposerCall(t)) return true;
                    }
                    return false;
                }
                for (var changed = true; changed;)
                {
                    changed = false;
                    foreach (var m in all)
                    {
                        if (IsComposerHome(m.DeclaringType)) continue;
                        var key = Key(m);
                        if (wrappers.Contains(key)) continue;
                        ParameterInfo[] ps;
                        try { ps = m.GetParameters(); } catch { continue; }
                        if (!ps.Any(p => typeof(Exception).IsAssignableFrom(p.ParameterType))) continue;
                        var b = BodyOf(m);
                        if (b != null && CallsAComposer(b)) { wrappers.Add(key); changed = true; }
                    }
                }

                var walked = new HashSet<string>(StringComparer.Ordinal);
                foreach (var m in all)
                {
                    if (IsComposerHome(m.DeclaringType)) continue;
                    var b = BodyOf(m);   // m itself, unless m is an async/iterator stub (its body is the state machine's, walked as its own m)
                    if (b == null || Key(b.Method) != Key(m)) continue;
                    var isWrapper = wrappers.Contains(Key(m));
                    for (var at = 0; at < b.Code.Count; at++)
                    {
                        var op = b.Code[at].Op;
                        if (op != OpCodes.Call && op != OpCodes.Callvirt && op != OpCodes.Newobj) continue;
                        var target = b.Target(at);
                        if (target == null || !IsComposerCall(target)) continue;
                        var offset = b.Code[at].Offset;
                        var composer = ExceptionTextIl.OwnerKey(m, machines) + " -> " + target.DeclaringType?.Name + "." + target.Name;
                        var handler = Enumerable.Range(0, b.Clauses.Count)
                            .Where(c => IsCatch(b.Clauses[c]) && Within(offset, b.Clauses[c].HandlerOffset, b.Clauses[c].HandlerLength))
                            .OrderBy(c => b.Clauses[c].HandlerLength).Select(c => (int?)c).FirstOrDefault();
                        var anchors = new List<(Body Body, int Clause)>();
                        if (handler is int h) anchors.Add((b, h));
                        else
                        {
                            if (isWrapper) continue;   // the wrapper composes its PARAMETER; its callers are anchored instead
                            anchors.AddRange(Enumerable.Range(0, b.Clauses.Count).Where(c => IsCatch(b.Clauses[c]) && !b.Propagates(c)).Select(c => (b, c)));
                            if (anchors.Count == 0)
                            {
                                var owner = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
                                var ob = Key(owner) == Key(m) ? null : BodyOf(owner);
                                if (ob != null)
                                    anchors.AddRange(Enumerable.Range(0, ob.Clauses.Count).Where(c => IsCatch(ob.Clauses[c]) && !ob.Propagates(c)).Select(c => (ob, c)));
                            }
                        }
                        if (anchors.Count == 0) { result.Unanchored.Add(composer + " IL_" + offset.ToString("X4")); continue; }
                        result.Anchors.Add(composer);
                        foreach (var (ab, clause) in anchors)
                        {
                            var cl = ab.Clauses[clause];
                            if (!walked.Add(Key(ab.Method) + "#" + cl.TryOffset + "/" + cl.HandlerOffset)) continue;
                            Walk(ab, clause, composer, registered, scope, overrides, BodyOf, machines, result);
                        }
                    }
                }
                return result;
            }

            private static void Walk(Body anchorBody, int anchorClause, string composer, HashSet<Type> registered,
                HashSet<Type> scope, Dictionary<string, List<MethodBase>> overrides, Func<MethodBase, Body?> bodyOf,
                IReadOnlyDictionary<Type, MethodBase> machines, Result result)
            {
                var clause = anchorBody.Clauses[anchorClause];
                var caught = CaughtType(clause);
                var visited = new HashSet<string>(StringComparer.Ordinal) { Key(anchorBody.Method) };
                var queue = new Queue<(Body Body, int Depth, string Path)>();

                Scan(anchorBody, 0, ExceptionTextIl.OwnerKey(anchorBody.Method, machines), anchorClause);
                while (queue.Count > 0)
                {
                    var (b, depth, path) = queue.Dequeue();
                    Scan(b, depth, path, null);
                }

                void Scan(Body b, int depth, string path, int? anchor)
                {
                    for (var i = 0; i < b.Code.Count; i++)
                    {
                        var x = b.Code[i];
                        if (anchor is int a && !Within(x.Offset, b.Clauses[a].TryOffset, b.Clauses[a].TryLength)) continue;
                        var isCall = x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt || x.Op == OpCodes.Newobj
                                     || x.Op == OpCodes.Ldftn || x.Op == OpCodes.Ldvirtftn;
                        if (!isCall) continue;
                        var target = b.Target(i);
                        if (target == null) continue;

                        if (x.Op == OpCodes.Newobj && target is ConstructorInfo ctor && ctor.DeclaringType is { } thrownType
                            && typeof(Exception).IsAssignableFrom(thrownType) && caught.IsAssignableFrom(thrownType)
                            && !thrownType.IsAbstract && !registered.Contains(thrownType) && !GuardTypes.Contains(thrownType)
                            && IsThrown(b.Code, i) && !Absorbed(b, x.Offset, thrownType, anchor))
                        {
                            var (constant, text) = MessageOf(b.Method, b.Code, i, ctor, scope);
                            if (constant)
                                result.Hits.Add(new Hit(ExceptionTextIl.OwnerKey(b.Method, machines) + " | " + thrownType.Name + " | " + text,
                                    composer, depth, path));
                            else if (PlainTypes.Contains(thrownType) && MessageDepth(ctor) is int md)
                                result.NonConstant.Add(new Hit(ExceptionTextIl.OwnerKey(b.Method, machines) + " | " + thrownType.Name + " | "
                                    + FirstLiteral(b.Method, b.Code, i, md, 0), composer, depth, path));
                        }

                        if (depth >= MaxCalleeDepth) continue;
                        if (AbsorbsEverything(b, x.Offset, anchor)) continue;
                        foreach (var callee in Targets(target, overrides))
                        {
                            if (callee.DeclaringType == null || !InScope(Def(callee.DeclaringType), scope)) continue;
                            if (IsComposerHome(callee.DeclaringType)) continue;
                            var cb = bodyOf(callee);
                            if (cb == null || !visited.Add(Key(cb.Method))) continue;
                            queue.Enqueue((cb, depth + 1, path + " > " + callee.DeclaringType.Name + "." + callee.Name));
                        }
                    }
                }
            }

            // ── helpers ──

            private static bool InScope(Type t, HashSet<Type> scope)
            {
                for (var cur = t; cur != null; cur = cur.DeclaringType) if (scope.Contains(cur)) return true;
                return false;
            }

            internal static bool IsComposerHome(Type? t)
                => t != null && (t == typeof(SafeErrorText) || t == typeof(ToastService) || t == typeof(CheckOutcome)
                                 || t.DeclaringType != null && IsComposerHome(t.DeclaringType));

            internal static bool IsBaseComposer(MethodBase c)
            {
                var dt = c.DeclaringType;
                if (dt == null) return false;
                ParameterInfo[] ps;
                try { ps = c.GetParameters(); } catch { return false; }
                if (!ps.Any(p => typeof(Exception).IsAssignableFrom(p.ParameterType))) return false;
                if (dt == typeof(SafeErrorText)) return c.Name is "For" or "ForResult" or "ForSharedStore" or "DetailFor" or "ForOwnQuery" or "Compose";
                // ShowLoggedError / ShowLoggedWarning (lane bundle-operator-error-text M1, critic C6): they compose the exception
                // for the circuit under the caller's reference, so a constant throw reaching one is lost there too.
                if (dt == typeof(ToastService)) return c.Name is "ShowError" or "ShowWarning" or "ShowLoggedError" or "ShowLoggedWarning";
                if (dt == typeof(CheckOutcome)) return c.Name == "Error";
                return false;
            }

            private static MethodBase? StateMachineBody(MethodBase m)
            {
                try
                {
                    var sm = m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                             ?? m.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
                    return sm?.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
                catch { return null; }
            }

            private static bool IsCatch(ExceptionHandlingClause c)
                => c.Flags == ExceptionHandlingClauseOptions.Clause || c.Flags == ExceptionHandlingClauseOptions.Filter;

            private static Type CaughtType(ExceptionHandlingClause c)
            {
                if (c.Flags != ExceptionHandlingClauseOptions.Clause) return typeof(Exception);
                try { return c.CatchType ?? typeof(Exception); } catch { return typeof(Exception); }
            }

            private static bool Within(int offset, int start, int length) => offset >= start && offset < start + length;

            private static bool Nested(ExceptionHandlingClause inner, ExceptionHandlingClause outer)
                => inner.TryOffset >= outer.TryOffset && inner.TryOffset + inner.TryLength <= outer.TryOffset + outer.TryLength;

            /// <summary>A typed catch (not the anchor; inside the anchor's try) around this offset catches the type and does not hand it on.</summary>
            private static bool Absorbed(Body b, int offset, Type thrown, int? anchor)
            {
                for (var c = 0; c < b.Clauses.Count; c++)
                {
                    var cl = b.Clauses[c];
                    if (cl.Flags != ExceptionHandlingClauseOptions.Clause || c == anchor) continue;
                    if (!Within(offset, cl.TryOffset, cl.TryLength) || !CaughtType(cl).IsAssignableFrom(thrown)) continue;
                    if (anchor is int a && !Nested(cl, b.Clauses[a])) continue;
                    if (!b.Propagates(c)) return true;
                }
                return false;
            }

            /// <summary>A catch of Exception (not the anchor; inside the anchor's try) around this call that hands nothing on.</summary>
            private static bool AbsorbsEverything(Body b, int offset, int? anchor)
            {
                for (var c = 0; c < b.Clauses.Count; c++)
                {
                    var cl = b.Clauses[c];
                    if (cl.Flags != ExceptionHandlingClauseOptions.Clause || c == anchor) continue;
                    if (!Within(offset, cl.TryOffset, cl.TryLength) || CaughtType(cl) != typeof(Exception)) continue;
                    if (anchor is int a && !Nested(cl, b.Clauses[a])) continue;
                    if (!b.Propagates(c)) return true;
                }
                return false;
            }

            /// <summary>The new exception reaches a throw on straight-line code (an object initializer, a local) after its newobj.</summary>
            private static bool IsThrown(List<I1ConfigStoreAnalyzer.Instr> code, int at)
            {
                for (var k = at + 1; k < code.Count && k <= at + 40; k++)
                {
                    var op = code[k].Op;
                    if (op == OpCodes.Throw) return true;
                    if (op == OpCodes.Ret || op == OpCodes.Leave || op == OpCodes.Leave_S || code[k].Targets.Length > 0) return false;
                    if (op == OpCodes.Newobj) return false;   // built before another object: an argument to it (an inner exception)
                }
                return false;
            }

            private static Dictionary<string, List<MethodBase>> Overrides(IEnumerable<Type> types)
            {
                var map = new Dictionary<string, List<MethodBase>>(StringComparer.Ordinal);
                void Add(MethodBase from, MethodBase to)
                {
                    var k = Key(from);
                    if (!map.TryGetValue(k, out var l)) map[k] = l = new();
                    l.Add(to);
                }
                foreach (var t in types)
                {
                    if (t.IsInterface) continue;
                    try
                    {
                        foreach (var i in t.GetInterfaces())
                        {
                            if (i.Assembly != t.Assembly) continue;
                            var im = t.GetInterfaceMap(i);
                            for (var k = 0; k < im.InterfaceMethods.Length; k++) Add(im.InterfaceMethods[k], im.TargetMethods[k]);
                        }
                    }
                    catch { /* a map that does not build is not followed */ }
                    MethodInfo[] ms;
                    try { ms = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                    catch { continue; }
                    foreach (var m in ms)
                    {
                        try
                        {
                            var b = m.GetBaseDefinition();
                            if (Key(b) != Key(m) && b.DeclaringType != null && b.DeclaringType.Assembly == t.Assembly) Add(b, m);
                        }
                        catch { /* not followed */ }
                    }
                }
                return map;
            }

            private static IEnumerable<MethodBase> Targets(MethodBase target, Dictionary<string, List<MethodBase>> overrides)
            {
                yield return target;
                if (overrides.TryGetValue(Key(target), out var l))
                    foreach (var o in l) yield return o;
            }

            // ── the message argument ──

            /// <summary>The plain framework types whose non-constant message the M4 fact reports.</summary>
            internal static readonly HashSet<Type> PlainTypes = new()
            {
                typeof(Exception), typeof(InvalidOperationException), typeof(ArgumentException), typeof(NotSupportedException),
            };

            /// <summary>The stack depth (from the newobj) of a plain constructor's "message" parameter, or null when it has none.</summary>
            private static int? MessageDepth(ConstructorInfo ctor)
            {
                var ps = ctor.GetParameters();
                for (var p = 0; p < ps.Length; p++)
                    if (ps[p].ParameterType == typeof(string) && ps[p].Name == "message") return ps.Length - 1 - p;
                return null;
            }

            /// <summary>
            /// The first literal fragment of a message value (an ldstr; the first literal argument of string.Concat; a format
            /// string up to its first hole; the first AppendLiteral of an interpolation handler), or "" when it has none.
            /// </summary>
            internal static string FirstLiteral(MethodBase m, List<I1ConfigStoreAnalyzer.Instr> code, int at, int depth, int nest)
            {
                if (nest > 6) return "";
                var k = AuthoredRefusalCensusTests.Producer(m, code, at, depth);
                if (k < 0) return "";
                var x = code[k];
                if (x.Op == OpCodes.Ldstr)
                {
                    try { return m.Module.ResolveString(x.Token); } catch { return ""; }
                }
                if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) return "";
                if (I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m) is not MethodInfo mi) return "";
                if (mi.DeclaringType == typeof(string) && mi.Name == "Concat" && mi.GetParameters().All(q => q.ParameterType == typeof(string)))
                {
                    var n = mi.GetParameters().Length;
                    for (var a = 0; a < n; a++)
                    {
                        var t = FirstLiteral(m, code, k, n - 1 - a, nest + 1);
                        if (t.Length > 0) return t;
                    }
                    return "";
                }
                if (mi.DeclaringType == typeof(string) && mi.Name == "Format")
                {
                    var qs = mi.GetParameters();
                    var f = Array.FindIndex(qs, q => q.ParameterType == typeof(string));
                    if (f < 0) return "";
                    var format = FirstLiteral(m, code, k, qs.Length - 1 - f, nest + 1);
                    var hole = format.IndexOf('{');
                    return hole < 0 ? format : format.Substring(0, hole);
                }
                if (mi.DeclaringType == typeof(DefaultInterpolatedStringHandler) && mi.Name == "ToStringAndClear")
                {
                    var first = "";
                    for (var j = k - 1; j >= 0; j--)
                    {
                        var y = code[j];
                        if (y.Op != OpCodes.Call && y.Op != OpCodes.Callvirt && y.Op != OpCodes.Newobj) continue;
                        var c = I1ConfigStoreAnalyzer.Resolve(m.Module, y.Token, m);
                        if (c?.DeclaringType != typeof(DefaultInterpolatedStringHandler)) continue;
                        if (c is ConstructorInfo) break;
                        if (c.Name == "AppendLiteral")
                        {
                            var t = FirstLiteral(m, code, j, 0, nest + 1);
                            if (t.Length > 0) first = t;
                        }
                    }
                    return first;
                }
                return "";
            }

            private static (bool Constant, string Text) MessageOf(MethodBase m, List<I1ConfigStoreAnalyzer.Instr> code, int at,
                ConstructorInfo ctor, HashSet<Type> scope)
            {
                var ps = ctor.GetParameters();
                var thrown = ctor.DeclaringType!;
                var appOwned = thrown.Assembly == typeof(SafeErrorText).Assembly || InScope(thrown, scope);
                var stringParams = Enumerable.Range(0, ps.Length).Where(p => ps[p].ParameterType == typeof(string)).ToList();
                var message = stringParams.Where(p => ps[p].Name == "message").ToList();
                var judged = message.Count > 0 ? message : appOwned ? stringParams : new List<int>();
                if (judged.Count == 0)
                    return appOwned && stringParams.Count == 0 ? (true, "(built by its constructor)") : (false, "");
                var texts = new List<string>();
                foreach (var p in judged)
                {
                    var (ok, text) = Text(m, code, at, ps.Length - 1 - p, 0);
                    if (!ok) return (false, "");
                    texts.Add(text);
                }
                return (true, string.Join(" / ", texts));
            }

            private static bool IsNumberLike(Type t)
                => t.IsPrimitive || t.IsEnum || t == typeof(decimal) || t == typeof(Enum)
                   || Nullable.GetUnderlyingType(t) is { } u && (u.IsPrimitive || u.IsEnum || u == typeof(decimal));

            private static bool IsLdarg(OpCode op)
                => op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3
                   || op == OpCodes.Ldarg_S || op == OpCodes.Ldarg;

            /// <summary>Is the value at <paramref name="depth"/> before <paramref name="at"/> constant or integer-built text?</summary>
            internal static (bool Ok, string Text) Text(MethodBase m, List<I1ConfigStoreAnalyzer.Instr> code, int at, int depth, int nest)
            {
                if (nest > 6) return (false, "");
                var k = AuthoredRefusalCensusTests.Producer(m, code, at, depth);
                if (k < 0) return (false, "");
                var x = code[k];
                if (x.Op == OpCodes.Ldstr)
                {
                    try { return (true, m.Module.ResolveString(x.Token)); } catch { return (false, ""); }
                }
                if (x.Op == OpCodes.Ldnull) return (true, "");
                if (IsLdarg(x.Op)) return Parameter(m, x, nest);
                if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) return (false, "");
                var c = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                if (c is not MethodInfo mi || mi.ReturnType != typeof(string)) return (false, "");
                var dt = mi.DeclaringType;
                if (dt == typeof(string) && mi.Name == "Concat" && mi.GetParameters().All(q => q.ParameterType == typeof(string)))
                {
                    var n = mi.GetParameters().Length;
                    var sb = new System.Text.StringBuilder();
                    for (var a = 0; a < n; a++)
                    {
                        var (ok, t) = Text(m, code, k, n - 1 - a, nest + 1);
                        if (!ok) return (false, "");
                        sb.Append(t);
                    }
                    return (true, sb.ToString());
                }
                if (dt == typeof(string) && mi.Name == "Format")
                {
                    var qs = mi.GetParameters();
                    var parts = new List<string>();
                    for (var a = 0; a < qs.Length; a++)
                    {
                        var d = qs.Length - 1 - a;
                        if (qs[a].ParameterType == typeof(string))
                        {
                            var (ok, t) = Text(m, code, k, d, nest + 1);
                            if (!ok) return (false, "");
                            parts.Add(t);
                        }
                        else if (qs[a].ParameterType == typeof(object))
                        {
                            var bx = AuthoredRefusalCensusTests.Producer(m, code, k, d);
                            if (bx < 0 || code[bx].Op != OpCodes.Box) return (false, "");
                            Type? boxed = null;
                            try { boxed = m.Module.ResolveType(code[bx].Token); } catch { /* unknown */ }
                            if (boxed == null || !IsNumberLike(boxed)) return (false, "");
                        }
                        else if (qs[a].ParameterType != typeof(IFormatProvider)) return (false, "");
                    }
                    return (true, string.Concat(parts));
                }
                if (mi.Name == "ToString" && dt != null && IsNumberLike(dt)) return (true, "{n}");
                if (mi.Name == "ToString" && k > 0 && code[k - 1].Op == OpCodes.Constrained)
                {
                    Type? on = null;
                    try { on = m.Module.ResolveType(code[k - 1].Token); } catch { /* unknown */ }
                    if (on != null && IsNumberLike(on)) return (true, "{n}");
                }
                if (dt == typeof(DefaultInterpolatedStringHandler) && mi.Name == "ToStringAndClear") return Interpolated(m, code, k, nest);
                if (AuthoredRefusalCensusTests.IsConstantValued(mi)) return (true, "{" + mi.Name + "}");
                return (false, "");
            }

            /// <summary>
            /// A string parameter of a PRIVATE method, never assigned and never taken as a delegate, whose argument is
            /// constant or integer-built at every call site in its assembly (the same rule AuthoredRefusalCensusTests applies).
            /// </summary>
            private static (bool Ok, string Text) Parameter(MethodBase m, I1ConfigStoreAnalyzer.Instr x, int nest)
            {
                if (!m.IsPrivate) return (false, "");
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null) return (false, "");
                int index;
                if (x.Op == OpCodes.Ldarg_0) index = 0;
                else if (x.Op == OpCodes.Ldarg_1) index = 1;
                else if (x.Op == OpCodes.Ldarg_2) index = 2;
                else if (x.Op == OpCodes.Ldarg_3) index = 3;
                else if (x.Op == OpCodes.Ldarg_S) index = il[x.Offset + 1];
                else index = BitConverter.ToUInt16(il, x.Offset + 2);
                if (!m.IsStatic)
                {
                    if (index == 0) return (false, "");
                    index--;
                }
                var ps = m.GetParameters();
                if (index >= ps.Length || ps[index].ParameterType != typeof(string)) return (false, "");
                if (I1ConfigStoreAnalyzer.Decode(il).Any(c => c.Op == OpCodes.Starg || c.Op == OpCodes.Starg_S)) return (false, "");
                var sites = AuthoredRefusalCensusTests.CallSites.Of(m.Module.Assembly);
                var key = Key(m);
                if (sites.Delegated.Contains(key) || !sites.Calls.TryGetValue(key, out var calls) || calls.Count == 0) return (false, "");
                foreach (var (caller, callerCode, at) in calls)
                {
                    var (ok, _) = Text(caller, callerCode, at, ps.Length - 1 - index, nest + 1);
                    if (!ok) return (false, "");
                }
                return (true, "{" + ps[index].Name + "}");
            }

            /// <summary>The appends between the handler's constructor and its ToStringAndClear: literals and number-like holes only.</summary>
            private static (bool Ok, string Text) Interpolated(MethodBase m, List<I1ConfigStoreAnalyzer.Instr> code, int toString, int nest)
            {
                var parts = new List<string>();
                for (var j = toString - 1; j >= 0; j--)
                {
                    var x = code[j];
                    if (x.Targets.Length > 0) return (false, "");
                    // Build round 4: the handler is built by `ldloca; call .ctor` OR by `newobj .ctor; stloc` (the second
                    // shape is specimen BadIntegerBuilt's, and five product throws' at cdc8d6f2); a newobj of any other
                    // type is skipped, as any other call is.
                    if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt && x.Op != OpCodes.Newobj) continue;
                    var c = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                    if (c?.DeclaringType != typeof(DefaultInterpolatedStringHandler)) continue;
                    if (c is ConstructorInfo) { parts.Reverse(); return (true, string.Concat(parts)); }
                    if (c.Name == "AppendLiteral")
                    {
                        var (ok, t) = Text(m, code, j, 0, nest + 1);
                        if (!ok) return (false, "");
                        parts.Add(t);
                    }
                    else if (c.Name == "AppendFormatted" && c is MethodInfo mi)
                    {
                        var ps = mi.GetParameters();
                        var hole = mi.IsGenericMethod ? mi.GetGenericArguments()[0] : ps[0].ParameterType;
                        if (hole == typeof(string))
                        {
                            var (ok, t) = Text(m, code, j, ps.Length - 1, nest + 1);
                            if (!ok) return (false, "");
                            parts.Add(t);
                        }
                        else if (IsNumberLike(hole)) parts.Add("{n}");
                        else return (false, "");
                    }
                    else return (false, "");
                }
                return (false, "");
            }
        }
    }

    /// <summary>Specimens for ComposedProductThrowCensusTests. Never called; only their IL is read.</summary>
    internal static class ComposedThrowSpecimens
    {
        private static bool Flag() => DateTime.UtcNow.Ticks > 0;

        internal static string BadSameMethod()
        {
            try { if (Flag()) throw new InvalidOperationException("a constant product sentence"); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        private static void ThrowsAConstant() => throw new InvalidOperationException("a constant sentence one call down");

        internal static string BadInACallee()
        {
            try { ThrowsAConstant(); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        internal static string BadIntegerBuilt(int status)
        {
            try { if (Flag()) throw new HttpRequestException($"Specimen API returned {status}"); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        private static async Task ThrowsBehindAnAwait()
        {
            await Task.Yield();
            throw new InvalidOperationException("a constant sentence behind an await");
        }

        internal static async Task<string> BadAsync()
        {
            try { await ThrowsBehindAnAwait(); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        private static string Describe(Exception failure) => "step failed: " + SafeErrorText.ForResult(failure, null);

        internal static string BadThroughAWrapper()
        {
            Exception? failure = null;
            try { if (Flag()) throw new InvalidOperationException("a constant sentence composed after the try"); }
            catch (Exception ex) { failure = ex; }
            return failure == null ? "ok" : Describe(failure);
        }

        internal static string GoodRegistered()
        {
            try { if (Flag()) throw new SQLTriage.Data.Parser.SourceParseException("a constant rule"); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        internal static string GoodOutsideText(string reply)
        {
            try { if (Flag()) throw new InvalidOperationException(reply); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        private static void Absorbs()
        {
            try { throw new InvalidOperationException("absorbed where it is thrown"); }
            catch (InvalidOperationException) { /* handled here */ }
        }

        internal static string GoodAbsorbedInTheCallee()
        {
            try { Absorbs(); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        internal static string GoodNoComposer()
        {
            try { if (Flag()) throw new InvalidOperationException("a constant sentence only logged"); return "ok"; }
            catch (Exception ex) { return ex.GetType().Name; }
        }

        internal static string BadHoleGuidance(string server)
        {
            try { if (Flag()) throw new InvalidOperationException($"The server {server} is not configured. Add it on the Servers page."); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        internal static string GoodAuthoredHole(string server)
        {
            try { if (Flag()) throw new AuthoredInvalidOperationException("That server is not configured. Add it on the Servers page.") { LogDetail = server }; return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }

        internal static string GoodGuard(object? arg)
        {
            try { if (arg is null) throw new ArgumentNullException(nameof(arg), "a guard's text"); return "ok"; }
            catch (Exception ex) { return SafeErrorText.ForResult(ex, null); }
        }
    }
}
