/* In the name of God, the Merciful, the Compassionate */

using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>The on-disk shape of <c>Config\signout-generations.json</c>.</summary>
    internal sealed class SignOutGenerationsFile
    {
        public string? Epoch { get; set; }
        public Dictionary<string, long>? Generations { get; set; }
    }

    // BM:SignOutGenerations.Class — a sign-out ends that principal's sign-in in EVERY browser (I3)
    /// <summary>
    /// <b>I3 (lane bundle-u8-lan-sign-in, Adrian 2026-11-24: "every browser for that user").</b> After a principal
    /// signs out, no session cookie or local-administrator proof issued to that principal before the sign-out admits
    /// anyone anywhere it is checked, and this survives a service restart.
    ///
    /// <para><b>How.</b> One counter per principal KEY (<see cref="KeyFor"/>), persisted beside rbac-users.json. Every
    /// ticket is stamped at sign-in with <c>"&lt;epoch&gt;:&lt;generation&gt;"</c> (<see cref="Stamp"/>, the ONE stamp
    /// call: <c>SqlTriageAuth.NewSessionIdentity</c>, <c>LocalAdministratorProof.NewTicket</c>,
    /// <see cref="StampExternalTicket"/>); <c>POST /auth/logout</c> raises the counter of every key the browser's
    /// tickets carry (<see cref="Bump"/>); <see cref="Admits"/> is the ONE decision, used by both cookie schemes
    /// (<see cref="ValidateTicketAsync"/>, so every AuthenticateAsync inherits it) and by the live circuit
    /// (<c>AppUserState</c>). A ticket whose generation is lower than the key's counter, or whose epoch is not this
    /// store's, or that carries no claim, or from which no key can be derived, is refused (fail closed).</para>
    ///
    /// <para><b>Epoch.</b> A store that did not load (missing, damaged, unreadable, malformed) starts a NEW random
    /// epoch, so every older ticket is refused once (rulings R2, R3, R11). The file is written the first time a ticket
    /// is stamped or a sign-out bumps, never at construction. A bump raises the counter IN MEMORY before the write, so
    /// a failed write still refuses copies until a restart (R9, text 7). Per process (R6): two hosts reading one file
    /// each load it at start.</para>
    ///
    /// <para>Guards: <c>SignOutGenerationsTests</c> (the store, <see cref="KeyFor"/>, <see cref="Admits"/>),
    /// <c>LogoutIsPostTests</c> (over a socket), <c>CompleteWindowsSignInTests.Every_ticket_scheme_is_wired_to_the_sign_out_store</c>
    /// (every cookie scheme checks, every OAuth scheme stamps), <c>AppUserStateTests</c> and
    /// <c>MainLayoutSignedOutRenderTests</c> (the circuit).</para>
    /// </summary>
    internal sealed class SignOutGenerations
    {
        /// <summary>The store's file name, beside rbac-users.json.</summary>
        internal const string FileName = "signout-generations.json";

        /// <summary>The key of a local-administrator proof minted for a Windows identity with no SID.</summary>
        internal const string NoSidProofKey = "sid:(none)";

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };

        private readonly object _lock = new();
        private readonly string _path;
        private readonly ILogger _logger;
        private readonly Dictionary<string, long> _generations = new(StringComparer.Ordinal);

        /// <summary>True once this instance's epoch is known to be on disk (loaded from the file, or written).</summary>
        private bool _persisted;

        /// <summary>This store's epoch: 32 hex characters. A ticket stamped with another epoch is refused.</summary>
        public string Epoch { get; }

        /// <summary>The file this store persists to.</summary>
        internal string FilePath => _path;

        /// <param name="path">The file (<see cref="FileName"/> in the Config folder; a temp path in tests).</param>
        internal SignOutGenerations(string path, ILogger logger)
        {
            _path = path;
            _logger = logger;

            var loaded = ConfigFileHelper.Load<SignOutGenerationsFile>(path, Json, out var outcome, out _);
            if (IsLoaded(outcome, loaded))
            {
                Epoch = loaded.Epoch!;
                foreach (var kv in loaded.Generations!) _generations[kv.Key] = kv.Value;
                _persisted = true;
                return;
            }

            Epoch = Guid.NewGuid().ToString("N");
            if (outcome != ConfigLoadOutcome.Missing)
                _logger.LogWarning(
                    "[Auth] The sign-out store {File} did not load ({Outcome}, or not the expected shape). A new epoch "
                    + "was started: every sign-in issued before now is refused once, and everybody signs in again.",
                    path, outcome);
        }

        /// <summary>The LOADED test: the file parsed, its epoch is 32 hex characters, and it has a map with no negative counter.</summary>
        private static bool IsLoaded(ConfigLoadOutcome outcome, SignOutGenerationsFile? content)
            => outcome == ConfigLoadOutcome.Loaded
               && content is { Epoch: { } epoch, Generations: { } generations }
               && IsHex32(epoch)
               && generations.Values.All(v => v >= 0);

        private static bool IsHex32(string s)
        {
            if (s.Length != 32) return false;
            foreach (var c in s)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        /// <summary>The counter for <paramref name="key"/> (0 when absent).</summary>
        public long Current(string key)
        {
            lock (_lock) return CurrentLocked(key);
        }

        private long CurrentLocked(string key) => _generations.TryGetValue(key, out var g) ? g : 0;

        /// <summary>
        /// The SignOutGeneration claim value for a ticket issued now to <paramref name="key"/>:
        /// <c>Epoch + ":" + Current(key)</c>. The first stamp of an instance whose epoch is not yet on disk writes the
        /// file; a failed write logs ONE Warning naming the file and the sign-in still succeeds (after a restart a new
        /// epoch refuses the ticket once).
        /// </summary>
        public string Stamp(string key)
        {
            lock (_lock)
            {
                var value = Epoch + ":" + CurrentLocked(key).ToString(CultureInfo.InvariantCulture);
                if (!_persisted)
                {
                    try
                    {
                        PersistLocked();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "[Auth] The sign-out store {File} could not be written at sign-in. This sign-in works until "
                            + "SQLTriage restarts; after a restart it is refused once.", _path);
                    }
                }
                return value;
            }
        }

        /// <summary>
        /// Records a sign-out of every key in <paramref name="keys"/>: (a) re-reads the file and, when it loads with
        /// THIS epoch, raises each in-memory counter to the file's where the file's is higher (another host bumped);
        /// a file that does not load, or holds another epoch, is ignored; (b) adds 1 to each key IN MEMORY; (c) writes
        /// the epoch and the whole map. A write failure throws to the caller AFTER (b), so the running process refuses
        /// copies anyway (R9).
        /// </summary>
        public void Bump(IReadOnlyCollection<string> keys)
        {
            lock (_lock)
            {
                var onDisk = ConfigFileHelper.Load<SignOutGenerationsFile>(_path, Json, out var outcome, out _);
                if (IsLoaded(outcome, onDisk) && string.Equals(onDisk.Epoch, Epoch, StringComparison.Ordinal))
                    foreach (var kv in onDisk.Generations!)
                        if (kv.Value > CurrentLocked(kv.Key)) _generations[kv.Key] = kv.Value;

                foreach (var key in keys)
                    _generations[key] = CurrentLocked(key) + 1;

                PersistLocked();
            }
        }

        /// <summary>The one writer: <see cref="ConfigFileHelper.Save{T}"/> (atomic) of the epoch and the whole map.</summary>
        private void PersistLocked()
        {
            ConfigFileHelper.Save(_path, new SignOutGenerationsFile
            {
                Epoch = Epoch,
                Generations = new Dictionary<string, long>(_generations, StringComparer.Ordinal),
            }, Json);
            _persisted = true;
        }

        // ── The one key function and the one decision ─────────────────────────

        /// <summary>
        /// The principal key of ONE ticket, read from that identity only (generation rule 2a: every issuer and every
        /// check calls this; no site builds a key itself): PrimarySid -> <c>sid:&lt;sid&gt;</c>; else the IdentityKey
        /// claim -> <c>id:&lt;lower&gt;</c>; else Email (the interim OAuth ticket) -> <c>id:&lt;lower&gt;</c>; else a
        /// local-administrator proof with no SID -> <see cref="NoSidProofKey"/>; else null (never admitted). A Windows
        /// person's session cookie and proof therefore share one counter.
        /// </summary>
        internal static string? KeyFor(ClaimsIdentity? ticket)
        {
            if (ticket is null) return null;
            var sid = ticket.FindFirst(ClaimTypes.PrimarySid)?.Value;
            if (!string.IsNullOrEmpty(sid)) return "sid:" + sid;
            var identityKey = ticket.FindFirst(SqlTriageAuthClaims.IdentityKey)?.Value;
            if (!string.IsNullOrEmpty(identityKey)) return "id:" + identityKey.ToLowerInvariant();
            var email = ticket.FindFirst(ClaimTypes.Email)?.Value;
            if (!string.IsNullOrEmpty(email)) return "id:" + email.ToLowerInvariant();
            if (string.Equals(ticket.AuthenticationType, LocalAdministratorProof.Scheme, StringComparison.Ordinal)
                && ticket.HasClaim(SqlTriageAuthClaims.LocalAdministrator, "true"))
                return NoSidProofKey;
            return null;
        }

        /// <summary>
        /// THE decision: true only when <paramref name="key"/> is not null, <paramref name="claimValue"/> parses as
        /// <c>&lt;32 hex&gt;:&lt;non-negative long&gt;</c>, the epoch is <paramref name="store"/>'s, and the generation is at
        /// least the key's counter (a HIGHER generation admits: a ticket issued after a bump whose write failed, read
        /// after a restart).
        /// </summary>
        internal static bool Admits(string? claimValue, string? key, SignOutGenerations? store)
        {
            if (key is null || store is null || string.IsNullOrEmpty(claimValue)) return false;
            if (claimValue.Length < 34 || claimValue[32] != ':') return false;
            var epoch = claimValue.Substring(0, 32);
            if (!IsHex32(epoch)) return false;
            if (!long.TryParse(claimValue.AsSpan(33), NumberStyles.None, CultureInfo.InvariantCulture, out var generation)) return false;
            if (!string.Equals(epoch, store.Epoch, StringComparison.Ordinal)) return false;
            return generation >= store.Current(key);
        }

        // ── The framework events (one shared static each, never a lambda) ─────

        private static int _unresolvableWarned;

        /// <summary>
        /// <c>OnValidatePrincipal</c> of EVERY cookie scheme (the session cookie and the local-administrator proof): the
        /// ticket is rejected unless <see cref="Admits"/> holds for its own identity. RbacService not resolvable is a
        /// rejection too (fail closed; one Warning per process). Runs inside every AuthenticateAsync of the scheme.
        /// </summary>
        internal static Task ValidateTicketAsync(CookieValidatePrincipalContext ctx)
        {
            var rbac = ctx.HttpContext.RequestServices?.GetService<RbacService>();
            if (rbac is null)
            {
                if (Interlocked.Exchange(ref _unresolvableWarned, 1) == 0)
                    Serilog.Log.Warning("[Auth] RbacService is not resolvable from the request's services, so every sign-in cookie is refused.");
                ctx.RejectPrincipal();
                return Task.CompletedTask;
            }

            var identity = ctx.Principal?.Identities.FirstOrDefault(i => i.IsAuthenticated);
            if (!Admits(identity?.FindFirst(SqlTriageAuthClaims.SignOutGeneration)?.Value, KeyFor(identity), rbac.SignOutGenerations))
                ctx.RejectPrincipal();
            return Task.CompletedTask;
        }

        /// <summary>
        /// <c>OnTicketReceived</c> of BOTH OAuth providers (Google, Microsoft): the provider signs its principal into the
        /// session cookie scheme before /auth/complete runs, so that interim ticket is stamped here, keyed by
        /// <see cref="KeyFor"/> (the email). The one issuer that resolves RbacService from the request, because an
        /// options event has no other way; not resolvable, or no key (no email), is no stamp, so the ticket is refused
        /// and /auth/complete answers auth_failed (R8).
        /// </summary>
        internal static Task StampExternalTicket(TicketReceivedContext ctx)
        {
            var rbac = ctx.HttpContext.RequestServices?.GetService<RbacService>();
            var identity = ctx.Principal?.Identities.FirstOrDefault(i => i.IsAuthenticated);
            var key = KeyFor(identity);
            if (rbac is null || identity is null || key is null)
            {
                Serilog.Log.Warning("[Auth] An external sign-in ticket was not stamped ({Why}); it will be refused.",
                    rbac is null ? "RbacService not resolvable" : "no identity key or email");
                return Task.CompletedTask;
            }

            identity.AddClaim(new Claim(SqlTriageAuthClaims.SignOutGeneration, rbac.SignOutGenerations.Stamp(key)));
            return Task.CompletedTask;
        }
    }
}
