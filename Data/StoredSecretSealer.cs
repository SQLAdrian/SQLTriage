/* In the name of God, the Merciful, the Compassionate */

using System.Collections;
using System.Reflection;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data
{
    /// <summary>
    /// Marks a config property that holds a STORED SECRET: a password, a token, a key, a webhook URL (the URL is the
    /// credential) or a header block that can carry an Authorization header.
    ///
    /// <para><b>THE INVARIANT (I-S, lane bundle-alert-channels-and-sealed-secrets):</b> no config store keeps a secret in
    /// plain text on disk. Every property carrying this mark is sealed by <see cref="StoredSecretSealer.Seal"/> at every
    /// save of its store, whoever filled it, and re-sealed by <see cref="StoredSecretSealer.ResealAtLoad{T}"/> at the
    /// store's first load. Classified from STRUCTURE by <c>StoredSecretCensusTests</c>: every public string property of
    /// every config type reachable from a walked store root carries this mark or sits in that census's not-secret table
    /// with its reason, and a mark on a type no walked root reaches goes red. The load-time re-seal is pinned by
    /// <c>StoredSecretResealAtLoadTests</c>.</para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class StoredSecretAttribute : Attribute
    {
    }

    /// <summary>What one load-time re-seal did. See <see cref="StoredSecretSealer.ResealAtLoad{T}"/>.</summary>
    public enum StoredSecretResealOutcome
    {
        /// <summary>Every marked value was empty or already sealed: nothing was written.</summary>
        NothingToSeal,
        /// <summary>This store already made its one attempt in this process.</summary>
        AlreadyAttempted,
        /// <summary>The plain values were sealed and the store's own write chokepoint saved them.</summary>
        Sealed,
        /// <summary>A value could not be protected, or did not read back: nothing changed, in memory or on disk.</summary>
        ProtectionFailed,
        /// <summary>The store's write chokepoint refused or failed: the in-memory config was restored.</summary>
        SaveRefused,
    }

    /// <summary>
    /// THE ONE sealer for <see cref="StoredSecretAttribute"/> fields. It walks a config object by reflection over the
    /// marked properties, nested config objects included, so a store seals the fields its MODEL marks and never a hand
    /// list (generation rule 2; the hand list in NotificationChannelService.SaveConfig missed Smtp.ClientSecret).
    /// Censused as a pass-through by <c>CredentialProtectionCallerCensusTests</c>; its walk and its behaviour per store
    /// by <c>StoredSecretCensusTests</c>; the load-time shape by <c>StoredSecretResealAtLoadTests</c>.
    /// </summary>
    public static class StoredSecretSealer
    {
        private const int MaxDepth = 8;

        /// <summary>One marked property on one object, with its dotted path from the root (for example <c>Smtp.ClientSecret</c>).</summary>
        public sealed class SecretField
        {
            internal SecretField(string path, object owner, PropertyInfo property)
            {
                Path = path;
                Owner = owner;
                Property = property;
            }

            public string Path { get; }
            internal object Owner { get; }
            internal PropertyInfo Property { get; }

            public string? Value
            {
                get => (string?)Property.GetValue(Owner);
                internal set => Property.SetValue(Owner, value);
            }
        }

        /// <summary>
        /// Every <see cref="StoredSecretAttribute"/> property reachable from <paramref name="root"/>, in declaration
        /// order, walking every nested config object that is not null. A mark on anything but a settable string throws:
        /// a secret this class cannot seal must not look sealed.
        /// </summary>
        public static IReadOnlyList<SecretField> Fields(object root)
        {
            ArgumentNullException.ThrowIfNull(root);
            var found = new List<SecretField>();
            Walk(root, string.Empty, 0, found);
            return found;
        }

        private static void Walk(object node, string prefix, int depth, List<SecretField> found)
        {
            var props = node.GetType()
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken);
            foreach (var p in props)
            {
                var path = prefix + p.Name;
                if (p.IsDefined(typeof(StoredSecretAttribute), inherit: true))
                {
                    if (p.PropertyType != typeof(string) || !p.CanWrite || p.SetMethod?.IsPublic != true)
                        throw new InvalidOperationException(
                            $"{node.GetType().FullName}.{p.Name} is marked [StoredSecret] but is not a publicly settable string, "
                            + "so it cannot be sealed. Mark only string properties with a public setter.");
                    found.Add(new SecretField(path, node, p));
                }
                else if (IsNestedConfigObject(p) && depth < MaxDepth && p.GetValue(node) is { } child)
                {
                    Walk(child, path + ".", depth + 1, found);
                }
            }
        }

        /// <summary>A nested config object: a settable class-typed property that is not a string and not a collection.</summary>
        internal static bool IsNestedConfigObject(PropertyInfo p) =>
            p.CanWrite
            && p.PropertyType.IsClass
            && p.PropertyType != typeof(string)
            && !typeof(IEnumerable).IsAssignableFrom(p.PropertyType);

        /// <summary>True for a value that is stored in plain text: not empty and not in a form CredentialProtector wraps.</summary>
        public static bool IsPlain(string? value) => !string.IsNullOrEmpty(value) && !CredentialProtector.IsEncrypted(value);

        /// <summary>The paths of the marked fields under <paramref name="root"/> that hold a plain-text value.</summary>
        public static IReadOnlyList<string> PlainFields(object root) =>
            Fields(root).Where(f => IsPlain(f.Value)).Select(f => f.Path).ToList();

        /// <summary>
        /// Seals, in place, every marked field under <paramref name="root"/> that is not empty and not already sealed,
        /// and returns the paths it sealed. An empty or null value stays as it is; a sealed value is never sealed twice.
        ///
        /// <para><b>A value that cannot be protected is left as it was.</b> The field is assigned only after
        /// <see cref="CredentialProtector.Encrypt"/> returns. On a refusal this logs the store, the file and the field
        /// (never the value) and lets <see cref="CredentialProtectionException"/> through, so a save writes nothing
        /// (the lane sweep2-sec1 rule, which <c>SealForStore</c> held for nine hand-listed fields before this).
        /// Fields earlier in the walk may already hold their sealed value in memory; that value decrypts to the same
        /// secret, so nothing is lost.</para>
        /// </summary>
        /// <exception cref="CredentialProtectionException">A marked value could not be protected on this machine.</exception>
        public static IReadOnlyList<string> Seal(object root, ILogger logger, string store, string file)
        {
            var sealedPaths = new List<string>();
            foreach (var field in Fields(root))
            {
                var value = field.Value;
                if (!IsPlain(value)) continue;
                string wrapped;
                try
                {
                    wrapped = CredentialProtector.Encrypt(value);
                }
                catch (CredentialProtectionException ex)
                {
                    logger.LogWarning(
                        "[{Store}] The {Field} value for {Path} could not be encrypted on this machine ({Cause}), "
                        + "so it was left as it was.", store, field.Path, file, ex.Cause);
                    throw;
                }
                field.Value = wrapped;
                sealedPaths.Add(field.Path);
            }
            return sealedPaths;
        }

        /// <summary>
        /// THE ONE load-time re-seal shape (S2), the portal intake SAS repair's shape
        /// (<c>PortalPublishRunner.ReprotectPlaintextIntakeSas</c>) over the marked fields of a whole store. A store calls
        /// it once its file loaded cleanly. When a marked value on disk is in plain text (written by hand, or by a build
        /// that did not seal that field), it seals a COPY, checks every sealed value decrypts back to what was loaded,
        /// and hands the copy to <paramref name="commit"/>, which swaps it in and saves through the store's own write
        /// chokepoint and refusal rules, putting the previous config back when the write is refused or fails.
        ///
        /// <para>ONCE per store instance (each store is a singleton, so once per process): <paramref name="attempted"/>
        /// is spent only when there is something to seal, so a clean load does not use the attempt. Logs name the store,
        /// the file and the fields, never a value. A refusal to protect leaves memory and disk as they were and the next
        /// process tries again. Pinned by <c>StoredSecretResealAtLoadTests</c>; censused as Background by
        /// <c>CredentialProtectionCallerCensusTests</c>.</para>
        /// </summary>
        internal static StoredSecretResealOutcome ResealAtLoad<T>(
            ref int attempted, T loaded, Func<T, T> copy, Func<T, bool> commit, ILogger logger, string store, string file)
            where T : class
        {
            var plain = PlainFields(loaded);
            if (plain.Count == 0) return StoredSecretResealOutcome.NothingToSeal;
            if (Interlocked.Exchange(ref attempted, 1) != 0) return StoredSecretResealOutcome.AlreadyAttempted;
            var names = string.Join(", ", plain);

            T candidate;
            try
            {
                candidate = copy(loaded);
            }
            catch (Exception ex)
            {
                logger.LogWarning("[{Store}] {Path} still holds {Fields} in plain text: the config could not be copied "
                    + "to seal them ({Error}). The file and this process keep the values they had; the next process tries again.",
                    store, file, names, ex.GetType().Name);
                return StoredSecretResealOutcome.ProtectionFailed;
            }

            IReadOnlyList<string> sealedPaths;
            try
            {
                sealedPaths = Seal(candidate, logger, store, file);
            }
            catch (CredentialProtectionException)
            {
                // Seal named the field. Nothing was swapped in, so memory and disk both keep what was loaded.
                logger.LogWarning("[{Store}] {Path} still holds {Fields} in plain text: sealing them at load failed, so "
                    + "the file and this process keep the values they had. The next process tries again.", store, file, names);
                return StoredSecretResealOutcome.ProtectionFailed;
            }

            // The round-trip is the safety argument: a sealed value that does not decrypt back to what was loaded is not
            // a protected copy of that secret, whatever it looks like.
            var before = Fields(loaded).ToDictionary(f => f.Path, f => f.Value, StringComparer.Ordinal);
            foreach (var field in Fields(candidate))
            {
                if (!sealedPaths.Contains(field.Path)) continue;
                bool readsBack;
                try
                {
                    readsBack = CredentialProtector.IsEncrypted(field.Value)
                        && string.Equals(CredentialProtector.Decrypt(field.Value), before[field.Path], StringComparison.Ordinal);
                }
                catch (Exception)
                {
                    readsBack = false;
                }
                if (!readsBack)
                {
                    logger.LogWarning("[{Store}] {Path} still holds {Fields} in plain text: the sealed {Field} value did not "
                        + "read back to what was loaded, so nothing was written.", store, file, names, field.Path);
                    return StoredSecretResealOutcome.ProtectionFailed;
                }
            }

            bool saved;
            try
            {
                saved = commit(candidate);
            }
            catch (Exception ex)
            {
                logger.LogWarning("[{Store}] Writing {Path} to seal {Fields} faulted ({Error}).", store, file, names, ex.GetType().Name);
                saved = false;
            }
            if (!saved)
            {
                logger.LogWarning("[{Store}] {Path} still holds {Fields} in plain text: the sealed values could not be "
                    + "written, so this process keeps the values it loaded. The next process tries again.", store, file, names);
                return StoredSecretResealOutcome.SaveRefused;
            }

            logger.LogInformation("[{Store}] {Path} held {Fields} in plain text; they are now sealed on disk.", store, file, names);
            return StoredSecretResealOutcome.Sealed;
        }
    }
}
