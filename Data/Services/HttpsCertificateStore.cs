/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;

namespace SQLTriage.Data.Services
{
    // BM:HttpsCertificateStore.Class — the HTTPS certificate survives a restart (U8 stage 4b, B2)
    /// <summary>
    /// Keeps each host's self-signed HTTPS certificate across restarts, so a thumbprint the client's users
    /// accepted once is not replaced (and warned about again) at every start. EVERY place that creates the
    /// HTTPS certificate goes through <see cref="LoadOrCreateVerified(string, string, out string)"/>: the
    /// service / <c>--server</c> host and desktop server mode. Census:
    /// <c>HttpsCertificateStoreTests.Only_the_store_creates_the_https_certificate</c> (STRUCTURE: IL).
    ///
    /// <para><b>INVARIANT.</b> A saved certificate is reused ONLY when every row of <see cref="Decide"/> passes
    /// (brief table 3.11; first failing check wins; there is no "reuse anyway" branch, and a fix round may not
    /// add one). The file is the PKCS#12 wrapped by DPAPI LocalMachine with its own entropy, created with a
    /// PROTECTED DACL of exactly three SIDs (SYSTEM, Administrators, the process user) set AT CREATION, never
    /// afterwards. Failure to save never fails start: the in-memory certificate is used and the next start
    /// regenerates. Guard: <c>HttpsCertificateStoreTests</c> (the table, the round trip, the DACL, a corrupt
    /// file, an unwritable folder, two hosts in one folder).</para>
    ///
    /// <para><b>What protects it, and what does not.</b> DPAPI LocalMachine stops an OFF-box copy being usable;
    /// it does not stop another process on this box (any local process can unwrap LocalMachine, as
    /// AuditLogService says for the same scope). The on-box control is the DACL. Under
    /// <c>NT SERVICE\SQLTriage</c> the process user is the virtual account, so the service reads its own file
    /// <c>[HTTPS] Using saved certificate</c> on its second start).</para>
    ///
    /// <para><b>Residuals, recorded.</b> (1) The certificate lives 365 days and is renewed at start inside
    /// 30 days; a host that runs more than 335 days without a restart serves an expired certificate until it
    /// restarts. (2) <c>--server</c> runs the service host, so it uses the service file name: a <c>--server</c>
    /// run from the service's own folder by another account writes a DACL without the virtual account, and the
    /// service then regenerates once (logged by the Replaced line). (3) No HSTS, ever, while the certificate
    /// is self-signed: HSTS would remove the browser's click-through.</para>
    /// </summary>
    public static class HttpsCertificateStore
    {
        /// <summary>The service / <c>--server</c> host's file (subject prefix "SQLTriage Service").</summary>
        public const string ServiceFileName = ".https-certificate.service.pfx";

        /// <summary>Desktop server mode's file (subject prefix "SQLTriage"): its own name, so one folder can run
        /// both hosts without each regenerating the other's certificate on alternate starts (SC-06).</summary>
        public const string ServerModeFileName = ".https-certificate.servermode.pfx";

        /// <summary>Renewed at start when it expires within this window.</summary>
        internal static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(30);

        internal const int MinimumRsaKeyBits = 2048;

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SQLTriage.HttpsCertificate.v1");

        /// <summary>Where a host's file lives: the config folder <c>CredentialProtector</c> keeps its key in.</summary>
        public static string PathFor(string fileName) => Path.Combine(AppContext.BaseDirectory, "config", fileName);

        /// <summary>What was read from the saved file (or that nothing usable was).</summary>
        internal sealed record CertificateFacts(
            bool Present,
            bool Readable,
            string? Subject,
            IReadOnlyList<string> SanDnsNames,
            IReadOnlyList<IPAddress> SanAddresses,
            DateTimeOffset NotBefore,
            DateTimeOffset NotAfter,
            int RsaKeyBits)
        {
            internal static readonly CertificateFacts Missing =
                new(false, false, null, Array.Empty<string>(), Array.Empty<IPAddress>(), default, default, 0);

            internal static readonly CertificateFacts Unreadable =
                new(true, false, null, Array.Empty<string>(), Array.Empty<IPAddress>(), default, default, 0);
        }

        /// <summary>
        /// RULE-6 SURFACE (brief table 3.11, first failing check wins): reuse the saved certificate, or create a
        /// new one and say why. <paramref name="hostAddresses"/> is what <c>Dns.GetHostEntry(hostName)</c> returns
        /// NOW (the same source <see cref="SelfSignedTlsCertificate.Create"/> fills the SAN from); null means the
        /// lookup FAILED, which skips the address check rather than regenerating. IPv6 scope ids are ignored.
        /// <paramref name="selfTest"/> runs only when every other row passed. Not a refusal surface, but written
        /// down so no fix round can add a "reuse anyway" branch. Guard:
        /// <c>HttpsCertificateStoreTests.Decide_matches_the_table</c>.
        /// </summary>
        internal static (bool Reuse, string Reason) Decide(
            CertificateFacts facts, string subjectPrefix, string hostName,
            IReadOnlyList<IPAddress>? hostAddresses, DateTimeOffset now, Func<bool> selfTest)
        {
            if (!facts.Present) return (false, "missing");
            if (!facts.Readable) return (false, "unreadable");
            if (!string.Equals(facts.Subject, ExpectedSubject(subjectPrefix, hostName), StringComparison.OrdinalIgnoreCase))
                return (false, "subject");
            if (!facts.SanDnsNames.Any(n => string.Equals(n, hostName, StringComparison.OrdinalIgnoreCase)))
                return (false, "name");
            if (hostAddresses != null
                && !hostAddresses.All(a => facts.SanAddresses.Any(s => SameAddress(s, a))))
                return (false, "address");
            if (facts.NotBefore > now) return (false, "not yet valid");
            if (facts.NotAfter - now < RenewalWindow) return (false, "renewal");
            if (facts.RsaKeyBits < MinimumRsaKeyBits) return (false, "key");
            if (!selfTest()) return (false, "handshake");
            return (true, "reuse");
        }

        internal static string ExpectedSubject(string subjectPrefix, string hostName) => $"CN={subjectPrefix} ({hostName})";

        private static bool SameAddress(IPAddress a, IPAddress b)
        {
            if (a.AddressFamily != b.AddressFamily) return false;
            // ScopeId is a property of the local interface, not of the address in the SAN.
            return a.GetAddressBytes().AsSpan().SequenceEqual(b.GetAddressBytes());
        }

        /// <summary>
        /// The certificate a host binds: the saved one when <see cref="Decide"/> says reuse, otherwise a new
        /// verified one (<see cref="SelfSignedTlsCertificate.CreateVerified"/>), saved for the next start. Null
        /// only when no certificate could complete a handshake, exactly as before (no HTTPS listener). Never
        /// throws because of the file.
        /// </summary>
        public static X509Certificate2? LoadOrCreateVerified(string subjectPrefix, string storePath, out string detail)
            => LoadOrCreateVerified(subjectPrefix, storePath, Serilog.Log.Logger, DateTimeOffset.UtcNow, out detail);

        internal static X509Certificate2? LoadOrCreateVerified(
            string subjectPrefix, string storePath, Serilog.ILogger log, DateTimeOffset now, out string detail)
        {
            var hostName = Dns.GetHostName();
            IReadOnlyList<IPAddress>? hostAddresses;
            try { hostAddresses = Dns.GetHostEntry(hostName).AddressList; }
            catch (Exception ex)
            {
                hostAddresses = null;
                log.Debug(ex, "[HTTPS] Could not resolve host addresses; the saved certificate's address check is skipped");
            }

            var saved = TryLoad(storePath, out var facts);
            string selfTestDetail = "";
            var (reuse, reason) = Decide(facts, subjectPrefix, hostName, hostAddresses, now,
                () => saved != null && SelfSignedTlsCertificate.PassesSelfTest(saved, out selfTestDetail));

            if (reuse && saved != null)
            {
                log.Information("[HTTPS] Using saved certificate {Thumbprint}, valid until {NotAfter:yyyy-MM-dd}.",
                    saved.Thumbprint, saved.NotAfter);
                detail = $"saved certificate, thumbprint {saved.Thumbprint}, {selfTestDetail}";
                return saved;
            }

            saved?.Dispose();

            var created = SelfSignedTlsCertificate.CreateVerified(subjectPrefix, out detail);
            if (created == null) return null;   // no HTTPS listener, exactly as before; nothing to save

            if (facts.Present)
                log.Information(
                    "[HTTPS] Replaced the saved certificate ({Reason}); browsers will warn once for the new one (thumbprint {Thumbprint}).",
                    reason, created.Thumbprint);
            else
                log.Information("[HTTPS] No saved certificate; created one (thumbprint {Thumbprint}).", created.Thumbprint);

            try
            {
                Save(created, storePath);
            }
            catch (Exception ex)
            {
                log.Warning(
                    "[HTTPS] Could not save the certificate ({Detail}); it will be regenerated at the next start, and browsers will warn again.",
                    SelfSignedTlsCertificate.Describe(ex));
            }

            return created;
        }

        /// <summary>Reads, unwraps and parses the file. Null with <see cref="CertificateFacts.Missing"/> or
        /// <see cref="CertificateFacts.Unreadable"/> when it cannot; never throws.</summary>
        private static X509Certificate2? TryLoad(string storePath, out CertificateFacts facts)
        {
            if (!File.Exists(storePath))
            {
                facts = CertificateFacts.Missing;
                return null;
            }

            X509Certificate2? cert = null;
            byte[]? pfx = null;
            try
            {
                var wrapped = File.ReadAllBytes(storePath);
                pfx = ProtectedData.Unprotect(wrapped, Entropy, DataProtectionScope.LocalMachine);
                cert = X509CertificateLoader.LoadPkcs12(pfx, (string?)null, SelfSignedTlsCertificate.KeyStorageFlags);
                if (!cert.HasPrivateKey)
                {
                    cert.Dispose();
                    facts = CertificateFacts.Unreadable;
                    return null;
                }

                var dns = new List<string>();
                var ips = new List<IPAddress>();
                foreach (var ext in cert.Extensions)
                {
                    if (ext is X509SubjectAlternativeNameExtension san)
                    {
                        dns.AddRange(san.EnumerateDnsNames());
                        ips.AddRange(san.EnumerateIPAddresses());
                    }
                }

                using var rsa = cert.GetRSAPublicKey();
                facts = new CertificateFacts(
                    Present: true, Readable: true, Subject: cert.Subject, SanDnsNames: dns, SanAddresses: ips,
                    NotBefore: new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero),
                    NotAfter: new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero),
                    RsaKeyBits: rsa?.KeySize ?? 0);
                return cert;
            }
            catch (Exception ex)
            {
                cert?.Dispose();
                Serilog.Log.Debug(ex, "[HTTPS] The saved certificate could not be read");
                facts = CertificateFacts.Unreadable;
                return null;
            }
            finally
            {
                if (pfx != null) CryptographicOperations.ZeroMemory(pfx);
            }
        }

        /// <summary>
        /// Writes the DPAPI-wrapped PKCS#12. The DACL is set AT CREATION on a temp file in the same folder
        /// (inheritance broken; Full Control to SYSTEM, Administrators and the process user, BY SID because
        /// account names are localised), then the temp file is moved over the target, which keeps that DACL.
        /// </summary>
        internal static void Save(X509Certificate2 cert, string storePath)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(storePath))!;
            Directory.CreateDirectory(dir);

            var pfx = cert.Export(X509ContentType.Pfx);
            byte[] wrapped;
            try { wrapped = ProtectedData.Protect(pfx, Entropy, DataProtectionScope.LocalMachine); }
            finally { CryptographicOperations.ZeroMemory(pfx); }

            var temp = Path.Combine(dir, Path.GetFileName(storePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileInfo(temp).Create(
                    FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Read, FileShare.None,
                    4096, FileOptions.None, ProtectedSecurity()))
                {
                    stream.Write(wrapped, 0, wrapped.Length);
                }
                SQLTriage.Data.AtomicFileMover.MoveOverTarget(temp, storePath);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
            }
        }

        /// <summary>The three SIDs the file grants, in order: SYSTEM, Administrators, the process user.</summary>
        internal static IReadOnlyList<SecurityIdentifier> AllowedSids()
        {
            var sids = new List<SecurityIdentifier>
            {
                new(WellKnownSidType.LocalSystemSid, null),          // S-1-5-18
                new(WellKnownSidType.BuiltinAdministratorsSid, null), // S-1-5-32-544
            };
            using var me = WindowsIdentity.GetCurrent();
            if (me.User != null && !sids.Contains(me.User)) sids.Add(me.User);
            return sids;
        }

        private static FileSecurity ProtectedSecurity()
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in AllowedSids())
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            return security;
        }
    }
}
