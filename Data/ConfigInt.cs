/* In the name of God, the Merciful, the Compassionate */

using System;
using Microsoft.Extensions.Configuration;

namespace SQLTriage.Data
{
    /// <summary>
    /// The ONE tolerant reader of an integer setting (lane ll-config-int-keys, after GAP-5's <see cref="CheckTimeout"/> model).
    ///
    /// <para><b>INVARIANT.</b> An integer setting whose value is not a number (<c>5m</c>, <c>abc</c>, a number too big for the
    /// type) reads as ABSENT, that is the reader's own default, at EVERY reader, so a typo in appsettings never stops
    /// SQLTriage from starting or a page from rendering. <see cref="ConfigurationValidator"/> warns once per such key, naming
    /// the key and the value the app then uses, and adds no error; a number out of range is still the error it always was. A
    /// page that shows the setting reads it here too, so it shows the value the readers use. Every reader of one key reads it
    /// here (a widening reader casts the int), so all readers agree on what is a number (<c>0x30</c> is 48 at each of them).</para>
    ///
    /// <para><c>GetValue&lt;int&gt;</c> throws <see cref="InvalidOperationException"/> on a value that is not a number; this
    /// type is the one place that catches it. Each caller passes its OWN default (they differ: the validator's 0 means "not
    /// set, skip the range check").</para>
    ///
    /// <para>Guarded by <c>ConfigIntKeyValueTests</c> (the six validator keys, every reader of them, the Settings display),
    /// <c>CheckTimeoutValueTests</c> (QueryTimeoutSeconds, read through here by <see cref="CheckTimeout"/>) and
    /// <c>CollectorCadenceCensusTests</c> (every collector cadence key a <see cref="CollectorCadenceAttribute"/> declares: read
    /// here with the declared const as the default, and by no GetValue anywhere under Data/).</para>
    /// </summary>
    public static class ConfigInt
    {
        /// <summary>The integer at <paramref name="key"/>; <paramref name="defaultValue"/> when it is absent or not a number.</summary>
        public static int Read(IConfiguration? configuration, string key, int defaultValue) =>
            Read(configuration, key, defaultValue, out _);

        /// <summary>As <see cref="Read(IConfiguration?, string, int)"/>; <paramref name="unreadable"/> is true when the key holds
        /// a value that is not a number (the validator warns on it).</summary>
        public static int Read(IConfiguration? configuration, string key, int defaultValue, out bool unreadable) =>
            ReadCore(configuration, key, defaultValue, out unreadable);

        private static T ReadCore<T>(IConfiguration? configuration, string key, T defaultValue, out bool unreadable)
            where T : struct
        {
            unreadable = false;
            if (configuration is null) return defaultValue;
            try
            {
                return configuration.GetValue<T>(key, defaultValue);
            }
            catch (InvalidOperationException)
            {
                unreadable = true;
                return defaultValue;
            }
        }
    }
}
