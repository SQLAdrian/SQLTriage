/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The one result shape of a history read (lane bundle-history-stores-honest, member
    /// governance-history-reads-cannot-tell-could-not-read-from-empty, D4).
    ///
    /// <para><b>Invariant (INV-H2).</b> What a history store returns is either what was stored or an explicit
    /// could-not-read that every caller shows as such, never an empty result that reads as "no history". Every public
    /// read of <see cref="GovernanceHistoryService"/>, <see cref="HistoricalPerformanceService"/> and
    /// <see cref="CodeHotspotsCacheService"/> that reaches the store returns <see cref="HistoryRead{T}"/> (or is in the
    /// census's exempt table with its reason). Census:
    /// HistoryReadCensusTests (the method set, from the IL). Behaviour: HistoryReadCouldNotReadTests (each read made to
    /// fail by a refused or a corrupted store, and the pages that show it).</para>
    /// </summary>
    public static class HistoryRead
    {
        /// <summary>The sentence a page shows when a history read failed. Copied VERBATIM from the baseline page's
        /// existing wording (Pages/BaselineProgress.razor, critic ruling C12): no new client-visible wording.</summary>
        public const string CouldNotReadText = "The history store could not be read just now. The application log has the reason.";

        /// <summary>The sentence a page shows when the failure was a refused store (its key is lost). Copied VERBATIM
        /// from the first sentence of the baseline page's refusal text (Pages/BaselineProgress.razor, C12).</summary>
        public const string StoreRefusedText = "The history store was refused: its key is missing or does not open it.";

        /// <summary>A read that returned what was stored (possibly nothing).</summary>
        public static HistoryRead<T> Read<T>(T value) => HistoryRead<T>.Read(value);

        /// <summary>A read that failed: <paramref name="empty"/> is the value a caller may still fall back to. A
        /// collection the reader had begun to fill is never handed on: see <see cref="HistoryRead{T}.EmptyOf"/>.</summary>
        public static HistoryRead<T> Failed<T>(T empty, Exception ex) => HistoryRead<T>.Failed(empty, ex);
    }

    /// <summary>A history read: the stored value, or a could-not-read (INV-H2, see <see cref="HistoryRead"/>).</summary>
    public sealed class HistoryRead<T>
    {
        private HistoryRead(T value, bool couldNotRead, bool storeRefused)
        {
            Value = value;
            CouldNotRead = couldNotRead;
            StoreRefused = storeRefused;
        }

        /// <summary>What was stored; on a failed read, an EMPTY value (never the rows read before the failure:
        /// <see cref="EmptyOf"/>).</summary>
        public T Value { get; }

        /// <summary>True when the read failed: <see cref="Value"/> is NOT "nothing stored".</summary>
        public bool CouldNotRead { get; }

        /// <summary>True when the failure was the store's refusal (its key is lost), as BaselineLookup.CouldNotRead tells.</summary>
        public bool StoreRefused { get; }

        /// <summary>The sentence a page shows for this read: null when it was read, else the refusal or the
        /// could-not-read sentence.</summary>
        public string? NoteText => !CouldNotRead ? null
            : StoreRefused ? HistoryRead.StoreRefusedText : HistoryRead.CouldNotReadText;

        public static HistoryRead<T> Read(T value) => new(value, false, false);

        /// <summary>Keeps only whether the cause was a refused store (critic C24): never the exception or its message.</summary>
        public static HistoryRead<T> Failed(T empty, Exception ex) =>
            new(EmptyOf(empty), true, ex is SqliteCipherHelper.StoreRefusedException);

        /// <summary>A failure already classified by an earlier read (BaselineLookup.CouldNotRead carries the refusal flag,
        /// not the exception): ComputeTransitions passes it on.</summary>
        public static HistoryRead<T> Failed(T empty, bool storeRefused) => new(EmptyOf(empty), true, storeRefused);

        /// <summary>
        /// The value a FAILED read carries (K7, W7-12, lane antigravity-waves-1-7-land): a reader that threw after N
        /// rows hands its half-filled list to <c>Failed</c>, and a caller that reads <see cref="Value"/> without the
        /// flag would then show N rows as if they were all of them. So a collection that holds anything is replaced
        /// here, at the ONE place every failed read passes through, by a NEW empty one of the same type: a
        /// <see cref="System.Data.DataTable"/> by its schema clone (columns kept, no rows); a dictionary or set with
        /// its comparer where the type takes one; any other collection by its parameterless constructor. A scalar,
        /// a null or an already empty collection is returned as it is. A collection type that cannot be rebuilt is
        /// cleared in place when it can be (an <see cref="System.Collections.IList"/>), which still leaves no row.
        /// Guard: HistoryReadOtherStoresCouldNotReadTests.A_failed_read_never_carries_the_rows_read_before_the_failure.
        /// </summary>
        internal static T EmptyOf(T value)
        {
            if (value is null || value is string) return value;
            if (value is System.Data.DataTable table)
                return table.Rows.Count == 0 ? value : (T)(object)table.Clone();
            if (value is not System.Collections.IEnumerable) return value;
            if (value is System.Collections.ICollection { Count: 0 }) return value;

            var type = value.GetType();
            if (type.IsArray) return (T)(object)Array.CreateInstance(type.GetElementType()!, 0);
            try
            {
                // Dictionary<,> and HashSet<> expose their comparer and take it back in a constructor: keep it, so
                // an OrdinalIgnoreCase lookup stays one.
                var comparer = type.GetProperty("Comparer")?.GetValue(value);
                if (comparer != null)
                {
                    foreach (var ctor in type.GetConstructors())
                    {
                        var ps = ctor.GetParameters();
                        if (ps.Length == 1 && ps[0].ParameterType.IsInstanceOfType(comparer))
                            return (T)ctor.Invoke(new[] { comparer });
                    }
                }
                if (type.GetConstructor(Type.EmptyTypes) != null)
                    return (T)Activator.CreateInstance(type)!;
            }
            catch (Exception)
            {
                // Rebuilding failed (a constructor that throws): fall through to clearing the instance in place.
            }

            if (value is System.Collections.IList { IsReadOnly: false, IsFixedSize: false } list)
                list.Clear();
            return value;
        }
    }
}
