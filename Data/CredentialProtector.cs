/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;


#pragma warning disable CA1416 // Windows-only API — project targets net8.0-windows
namespace SQLTriage.Data
{
    /// <summary>
    /// Encrypts and decrypts sensitive strings using layered encryption:
    ///   "enc:"  — DPAPI CurrentUser scope (interactive user, original). READ ONLY since lane
    ///            sweep2-sec1 (2026-09-22): existing values still decrypt, and nothing writes one.
    ///   "aes:"  — AES-256-GCM with DPAPI-protected machine key (works for services + any user)
    ///
    /// Decryption tries all formats automatically.
    /// New encryptions use AES-256-GCM by default (strongest, cross-account on same machine).
    ///
    /// <para>⚠ REVIEWED 2026-08-20 for the C1 DPAPI-scope ruling (move wraps to CurrentUser with a
    /// LocalMachine read-fallback, but only for stores one account both writes and reads).
    /// <c>.credential-key</c> stays LocalMachine: it is resolved at
    /// <c>Path.Combine(AppContext.BaseDirectory, "config", ".credential-key")</c> — the shared
    /// install folder, not a per-user profile path — and <c>AddSharedServices</c> wires this class
    /// into BOTH hosts (<c>App.xaml.cs</c> for the interactive desktop app, <c>WindowsServiceHost.cs</c>
    /// for the installed service), which normally run as two different Windows accounts against the
    /// SAME install. A server password saved by an operator in the desktop app must still decrypt
    /// for a scheduled scan running as <c>NT SERVICE\SQLTriage</c>, and DPAPI CurrentUser data is
    /// bound to the SID that wrapped it — a CurrentUser write here would make that cross-account read
    /// fail outright, not just add a fallback. This is a genuinely SHARED store; see
    /// WORKLIST-2026-08-20-app-lane-wave.md needsRuling for the consolidated finding across all four
    /// LocalMachine-DPAPI sites.</para>
    /// </summary>
    public static class CredentialProtector
    {
        private static readonly byte[] AppEntropy =
            Encoding.UTF8.GetBytes("SQLTriage.SQLTriage.v1");

        // AES key file location — next to the exe, protected by NTFS + DPAPI machine scope
        private static readonly string KeyFilePath =
            Path.Combine(AppContext.BaseDirectory, "config", ".credential-key");

        // TEST SEAM (lane sweep2-sec1). Null everywhere except inside a test that called
        // OverridePrimaryForThisAsyncFlow. An AsyncLocal, not a static, so a test that makes protection
        // fail changes only its own flow and never a test running beside it. No product code sets it;
        // CredentialProtectionCallerCensusTests checks that from the IL.
        private static readonly System.Threading.AsyncLocal<Func<string, string>?> PrimaryForThisFlow = new();

        /// <summary>
        /// TEST SEAM. Replaces the primary protection for the calling async flow only, until the result
        /// is disposed, so a caller of <see cref="Encrypt"/> (a store's load-time migration, a save) can
        /// be driven with protection failing. Never called by product code.
        /// </summary>
        internal static IDisposable OverridePrimaryForThisAsyncFlow(Func<string, string> primary)
        {
            var previous = PrimaryForThisFlow.Value;
            PrimaryForThisFlow.Value = primary;
            return new PrimaryRestore(previous);
        }

        private sealed class PrimaryRestore : IDisposable
        {
            private readonly Func<string, string>? _previous;
            public PrimaryRestore(Func<string, string>? previous) => _previous = previous;
            public void Dispose() => PrimaryForThisFlow.Value = _previous;
        }

        // ────────────────────────────────────────────────────────────────
        //  Public API
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Encrypts a plaintext string with AES-256-GCM under the machine-scope credential key.
        ///
        /// <para><b>THE INVARIANT (lane sweep2-sec1, ruled 2026-09-22 by Adrian): no code path ever
        /// replaces a stored secret with an empty or unreadable value because protection failed, and no
        /// credential this class stores is written under DPAPI CurrentUser</b> (LicenseService and
        /// DpapiKeyStore wrap KEY MATERIAL, not a stored credential, under CurrentUser by an earlier
        /// ruling; this invariant does not cover those). So there is no fallback. When the
        /// machine-scope key cannot be used, this throws <see cref="CredentialProtectionException"/> and
        /// produces nothing to store. Until this lane it fell back to DPAPI CurrentUser ("enc:"), which
        /// only the Windows account that wrote it can read (the installed service cannot), and it
        /// returned "" when that failed too, which callers then stored over the value they had.</para>
        ///
        /// <para>What a caller does with the refusal: a save a person is waiting on shows it and stores
        /// nothing new; a background or load-time path keeps the value it had and logs the store and the
        /// field, never the value. Every product caller that reaches this API directly, or through a
        /// method registered as passing the refusal on (<see cref="Models.ServerConnection.SetPassword"/>
        /// is one), is enumerated from the IL and classified in
        /// <c>CredentialProtectionCallerCensusTests</c>, which declares what that walk cannot see. It goes red on a new caller,
        /// on a caller that disappears, and on a caller with no catch around the call.</para>
        ///
        /// <para>A null or empty input still returns "": clearing a value is a deliberate act.</para>
        /// </summary>
        /// <exception cref="CredentialProtectionException">The value could not be protected on this machine.</exception>
        public static string Encrypt(string? plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return string.Empty;

            return EncryptWith(plainText, PrimaryForThisFlow.Value ?? EncryptAesGcm);
        }

        /// <summary>
        /// TEST SEAM (lane sweep2-sec1, the brief's H5 ruling). <see cref="Encrypt"/> with the primary
        /// protection passed in, so a test can make the primary fail without planting, rotating or
        /// deleting the test host's <c>config/.credential-key</c>, which is process-global (rotating it
        /// once turned a green run red; see CredentialProtectorKeyPostureTests). The public API passes
        /// <see cref="EncryptAesGcm"/>.
        /// </summary>
        internal static string EncryptWith(string plainText, Func<string, string> primary)
        {
            try
            {
                return primary(plainText);
            }
            catch (KeyAsideRefusedException refusal)
            {
                // The machine-scope credential key was deliberately NOT replaced (posture (b) or (c),
                //
                // Until lane sweep2-sec1 this arm saved the value under DPAPI CurrentUser instead
                // (MEASURED 2026-08-10 by planting a foreign-entropy key, and again 2026-09-22 through
                // EncryptWith: the value starts "enc:"). Only the account that wrote it can read that,
                // sweep2-sec1 ruling 3): refuse instead. The operator loses the password they just typed
                // and is told why, which is recoverable. A value nobody else can read is not.
                Serilog.Log.Error(refusal,
                    "[CredentialProtector] The credential key was deliberately not replaced, so this "
                    + "credential was NOT saved. Anything already stored is unchanged. Fix the key file "
                    + "named in the refusal above, then save the credential again.");
                throw new CredentialProtectionException(
                    "the credential key file could not be read, and it was deliberately not replaced", refusal);
            }
            catch (Exception primaryEx)
            {
                // Any other failure of the machine-scope path: the key file could not be read, created
                // app that is not elevated, on a service install, gets UnauthorizedAccessException
                // reading the key, because tools/Deploy-SQLTriageService.ps1 grants it to SYSTEM,
                // Administrators and the service only. Until lane sweep2-sec1 this arm also fell back to
                Serilog.Log.Error(primaryEx,
                    "[CredentialProtector] The credential could not be encrypted with the machine-scope "
                    + "key, so it was NOT saved. Anything already stored is unchanged.");
                throw new CredentialProtectionException(CauseOf(primaryEx), primaryEx);
            }
        }

        /// <summary>The short cause a person reads, by the kind of failure. Never the value.</summary>
        private static string CauseOf(Exception ex) => ex switch
        {
            UnauthorizedAccessException => "this Windows account may not read or write the credential key file",
            IOException => "the credential key file could not be read or written",
            CryptographicException => "Windows could not protect the credential key for this machine",
            _ => "the credential key could not be used",
        };

        /// <summary>
        /// Decrypts a string. Auto-detects format: aes:, enc:, or legacy plaintext.
        /// </summary>
        public static string Decrypt(string? encryptedText)
        {
            if (string.IsNullOrEmpty(encryptedText))
                return string.Empty;

            // AES-256-GCM (preferred)
            if (encryptedText.StartsWith("aes:", StringComparison.Ordinal))
                return DecryptAesGcm(encryptedText);

            // DPAPI CurrentUser (legacy)
            if (encryptedText.StartsWith("enc:", StringComparison.Ordinal))
                return DecryptDpapi(encryptedText, "enc:");

            // No prefix: plain text, returned as it is. KEPT (ruling R1 of lane
            // onboarding-stores-plaintext-sql-password): the CLI's memory-only connections
            // (Cli/EphemeralConnectionFactory.cs) and legacy stores reach here. Deliberately NOT logged
            // (lane connection-store-legacy-plaintext-stays-at-rest, 2026-10-24): the old warning said
            // "will be re-encrypted on next save", which this method cannot know, and it fired on every
            // SQL-auth --audit run, whose connection is never saved. Whether a stored value gets
            // encrypted on disk is the owning store's to say: ServerConnectionManager.LoadConnections
            // logs its own migration.
            return encryptedText;
        }

        /// <summary>
        /// Returns true if the value is already encrypted (any supported format).
        /// </summary>
        public static bool IsEncrypted(string? value)
        {
            return value != null && (
                value.StartsWith("enc:", StringComparison.Ordinal) ||
                value.StartsWith("aes:", StringComparison.Ordinal));
        }

        // ────────────────────────────────────────────────────────────────
        //  AES-256-GCM  (96-bit nonce, 128-bit tag, 256-bit key)
        // ────────────────────────────────────────────────────────────────

        private static string EncryptAesGcm(string plainText)
        {
            var key = GetOrCreateAesKey();
            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            var result = AesGcmHelper.Encrypt(plainBytes, key);
            return "aes:" + Convert.ToBase64String(result);
        }

        private static string DecryptAesGcm(string encryptedText)
        {
            try
            {
                var key = GetOrCreateAesKey();
                var data = Convert.FromBase64String(encryptedText.Substring(4));
                var plainBytes = AesGcmHelper.Decrypt(data, key);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (CryptographicException ex)
            {
                Serilog.Log.Warning(ex, "[CredentialProtector] AES-GCM decryption failed — credential may be corrupted or tampered with");
                return string.Empty;
            }
            catch (FormatException ex)
            {
                Serilog.Log.Warning(ex, "[CredentialProtector] AES-GCM decryption failed — invalid Base64 format");
                return string.Empty;
            }
            catch (KeyAsideRefusedException ex)
            {
                // there is no key to decrypt with and this value cannot be read. The empty string is
                // this method's existing answer for "cannot decrypt", and it is the honest one here:
                // the value is intact on disk and readable again the moment the key file is. The
                // reason was already logged at Error where the refusal was raised, with the path and
                // the recovery step; this line records which credential read it stopped.
                Serilog.Log.Error(ex,
                    "[CredentialProtector] A saved credential could not be decrypted because the "
                    + "credential key was deliberately not replaced. See the refusal logged above.");
                return string.Empty;
            }
        }

        /// <summary>
        /// Gets or creates a 256-bit AES key, stored on disk protected by DPAPI LocalMachine scope.
        /// This allows any process on the machine to use the key (including Windows Services).
        /// </summary>
        private static byte[] GetOrCreateAesKey()
        {
            var regenerating = false;

            if (File.Exists(KeyFilePath))
            {
                try
                {
                    var protectedKey = File.ReadAllBytes(KeyFilePath);

                    // CENSUSED 2026-08-10 (posture (a)): there is NO length gate on this return, and
                    // none was added. The wrong-length ruling is about branches that regenerate over
                    // material DPAPI handed back; this branch has none to make safe, because it uses
                    // whatever length it gets. Adding a gate here would create the destructive branch
                    // the ruling exists to remove. What a wrong-length key does INSTEAD is measured by
                    // CredentialProtectorKeyPostureTests: AES-GCM refuses a non-AES length at the
                    // point of use, and accepts 16 or 24 bytes as a shorter AES key. This build only
                    // ever mints 32, and pinning the length at the point of use is a ruling nobody
                    // has taken.
                    return ProtectedData.Unprotect(protectedKey, AppEntropy, DataProtectionScope.LocalMachine);
                }
                catch (CryptographicException ex)
                {
                    // MED (2026-07-07): the key file EXISTS but won't unwrap. Overwriting it makes
                    // every stored 'aes:' credential undecryptable forever, silently (Decrypt just
                    // returns empty). Preserve it aside so a transient DPAPI fault is recoverable,
                    // and log LOUDLY — never fail silently on a data-affecting event.
                    Serilog.Log.Error(ex, "[CredentialProtector] Could not unwrap credential AES key at {Path}; preserving aside and regenerating (saved passwords will need re-entry)", KeyFilePath);
                    RefuseUnlessPreserved(KeyAsideLifecycle.SetAside(KeyFilePath, AsideLog));
                    regenerating = true;
                }
            }

            // Generate new 256-bit key
            var newKey = new byte[32];
            RandomNumberGenerator.Fill(newKey);

            // Protect with DPAPI LocalMachine scope (any user/service on this machine can decrypt)
            var protectedBytes = ProtectedData.Protect(newKey, AppEntropy, DataProtectionScope.LocalMachine);

            var dir = Path.GetDirectoryName(KeyFilePath);
            if (dir != null && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllBytes(KeyFilePath, protectedBytes);

            // Restrict file permissions (best-effort — NTFS ACL)
            try
            {
                var fileInfo = new FileInfo(KeyFilePath);
                fileInfo.Attributes |= FileAttributes.Hidden;
            }
            catch (Exception ex) { Serilog.Log.Debug(ex, "[CredentialProtector] Failed to set hidden attribute on key file"); }

            // The discriminate-and-prove lifecycle (HOUSE RULE 2026-08-09), and only on the path
            // that regenerated: a first-run install has nothing set aside and nothing to reconcile,
            // and this method is called on EVERY encrypt and decrypt, so a sweep on the happy path
            // would put a directory enumeration and an unwrap in front of each one. Both steps run
            // here, in this order, because the cleanup is authorised by the proof and by nothing else.
            if (regenerating)
            {
                var proof = KeyAsideLifecycle.ProveReplacement(
                    KeyFilePath, newKey, AppEntropy, DataProtectionScope.LocalMachine);

                // Reconcile BEFORE the refusal: it deletes nothing on an unproven proof (it is handed
                // the same one) and it names every preserved file in the log, which is what the
                // refusal tells the operator to go and look for.
                KeyAsideLifecycle.ReconcileAsides(
                    KeyFilePath, newKey, AppEntropy, DataProtectionScope.LocalMachine, proof, AsideLog);

                // this ruling the failure was logged at Error and the key was used anyway, so a
                // password saved after it looked saved and could not be read back after a restart.
                if (!proof.Proven)
                {
                    const string atStake = "passwords saved under a key the next start cannot read would come back "
                        + "empty after that restart, with nothing said at the time they were saved";
                    var message = KeyAsideLifecycle.RefusalNotProven(KeyFilePath, atStake, proof.Detail);
                    Serilog.Log.Error("[CredentialProtector] {Message}", message);   // the full text: the log only
                    throw new KeyAsideRefusedException(atStake);                      // INV-AUTH: the path-free sentence
                }
            }

            return newKey;
        }

        /// <summary>
        /// material it could not preserve.
        ///
        /// <para>What the caller sees: <see cref="Encrypt"/> turns this refusal into a
        /// <see cref="CredentialProtectionException"/>, so a credential being saved is NOT saved and the
        /// caller is told. Until lane sweep2-sec1 (2026-09-22) it fell back to DPAPI CurrentUser
        /// instead, a scope only the writing account can read.
        /// <see cref="DecryptAesGcm"/> catches this refusal explicitly and returns the empty string,
        /// which is what it already does for every value it cannot decrypt. Nothing is cached, so a
        /// file that was briefly locked is retried on the next encrypt or decrypt.</para>
        /// </summary>
        private static void RefuseUnlessPreserved(KeyAsideResult aside)
        {
            if (aside.SafeToOverwrite) return;

            const string atStake = "every password already saved under it could never be decrypted again";
            var message = KeyAsideLifecycle.RefusalNotPreserved(KeyFilePath, atStake, aside);
            Serilog.Log.Error("[CredentialProtector] {Message}", message);   // the full text: the log only
            throw new KeyAsideRefusedException(atStake, aside.Obstruction);   // INV-AUTH: the path-free sentence
        }

        /// <summary>Routes <see cref="KeyAsideLifecycle"/>'s sentences into this class's log prefix.</summary>
        private static void AsideLog(bool isError, Exception? error, string message)
        {
            if (isError) Serilog.Log.Error(error, "[CredentialProtector] {Message}", message);
            else Serilog.Log.Warning(error, "[CredentialProtector] {Message}", message);
        }

        // ────────────────────────────────────────────────────────────────
        //  DPAPI (legacy, kept for backward compatibility)
        // ────────────────────────────────────────────────────────────────

        // No EncryptDpapi: its only callers were the two CurrentUser fallback arms closed in lane
        // sweep2-sec1. DecryptDpapi stays, so an "enc:" value written before then still reads.

        private static string DecryptDpapi(string encryptedText, string prefix)
        {
            try
            {
                string base64 = encryptedText.Substring(prefix.Length);
                byte[] encryptedBytes = Convert.FromBase64String(base64);

                // Try CurrentUser first (original), then LocalMachine (service mode)
                try
                {
                    byte[] decryptedBytes = ProtectedData.Unprotect(encryptedBytes, AppEntropy, DataProtectionScope.CurrentUser);
                    return Encoding.UTF8.GetString(decryptedBytes);
                }
                catch (CryptographicException)
                {
                    byte[] decryptedBytes = ProtectedData.Unprotect(encryptedBytes, AppEntropy, DataProtectionScope.LocalMachine);
                    return Encoding.UTF8.GetString(decryptedBytes);
                }
            }
            catch (CryptographicException ex)
            {
                Serilog.Log.Warning(ex, "[CredentialProtector] DPAPI decryption failed — credential may be from a different machine or user");
                return string.Empty;
            }
            catch (FormatException ex)
            {
                Serilog.Log.Warning(ex, "[CredentialProtector] DPAPI decryption failed — invalid Base64 format, returning raw value");
                return encryptedText;
            }
        }
    }

    /// <summary>
    /// Thrown by <see cref="CredentialProtector.Encrypt"/> when a value cannot be protected with the
    /// machine-scope key. Nothing was produced to store. The message is written for the operator (what
    /// failed, and that nothing was saved), because two save surfaces show it as it is. It never holds
    /// the value.
    /// </summary>
    public sealed class CredentialProtectionException : Exception
    {
        internal CredentialProtectionException(string cause, Exception inner)
            : base("The credential could not be encrypted on this machine: " + cause
                   + ". Nothing was saved, and anything already stored is unchanged.", inner)
            => Cause = cause;

        /// <summary>The short cause, without the sentence around it.</summary>
        public string Cause { get; }
    }
}
#pragma warning restore CA1416
