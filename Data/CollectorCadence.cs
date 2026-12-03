/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace SQLTriage.Data
{
    /// <summary>How dear one run of a collector's query is (ruled 2026-11-17): HEAVY is over the measured light line of
    /// 100 ms CPU, 10,000 reads or 500 ms a run, or 60 CPU-s a day; LIGHT is under it on a measured row; UNMEASURED has no
    /// measured row yet and names the queue item that measures it. Never Light without a measured row.</summary>
    public enum CostClass
    {
        Light,
        Heavy,
        Unmeasured,
    }

    /// <summary>The unit of a cadence setting's value, as its config key reads it. The value of each member is its length
    /// in seconds.</summary>
    public enum CadenceUnit
    {
        Seconds = 1,
        Minutes = 60,
        Hours = 3600,
    }

    /// <summary>
    /// default cadence, and no heavy one runs more often than its cadence says.
    ///
    /// <para>One attribute per cadence a collector runs (AllowMultiple): its name, its <see cref="CostClass"/>, the config
    /// key a client sets to change it (empty for a cadence held in a constant), its default as ONE named const of the
    /// collector (or of <see cref="ReaderType"/>), and the key's unit. The same const is the reader's default and fallback
    /// (<c>ConfigInt.Read(configuration, key, TheConst)</c>), so the declaration and the behaviour cannot drift apart.</para>
    ///
    /// <para>Guard, by real name: CollectorCadenceCensusTests (Roslyn over Data/**/*.cs): every host-started service that
    /// reaches a server and every IDeferrableEngine carries one or sits in its EXEMPT table with a reason; each keyed
    /// declaration's default is the const its reader passes to ConfigInt.Read. The collection report
    /// (<see cref="Services.CollectionReportBuilder"/>) reads the same declarations through
    /// <see cref="CollectorCadenceRegistry"/>.</para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class CollectorCadenceAttribute : Attribute
    {
        public CollectorCadenceAttribute(string name, CostClass costClass, string configKey, int defaultValue, CadenceUnit unit)
        {
            Name = name;
            CostClass = costClass;
            ConfigKey = configKey;
            DefaultValue = defaultValue;
            Unit = unit;
        }

        /// <summary>What runs, as a DBA says it ("Deadlock read").</summary>
        public string Name { get; }

        public CostClass CostClass { get; }

        /// <summary>The IConfiguration key a client sets (appsettings.json), or a store key written as
        /// "&lt;file&gt;:&lt;key&gt;"; empty when the cadence is a constant.</summary>
        public string ConfigKey { get; }

        /// <summary>The default, in <see cref="Unit"/>.</summary>
        public int DefaultValue { get; }

        public CadenceUnit Unit { get; }

        /// <summary>The default in seconds.</summary>
        public int DefaultSeconds => DefaultValue * (int)Unit;

        /// <summary>The type whose code reads <see cref="ConfigKey"/> when it is not the collector itself
        /// (MetricRetentionOptions for the retained panel history).</summary>
        public Type? ReaderType { get; set; }

        /// <summary>The instance property (a TimeSpan) that holds the running cadence; the collection report reads it from
        /// the running host. Default: IDeferrableEngine.LiveTickInterval.</summary>
        public string EffectiveMember { get; set; } = nameof(Services.IDeferrableEngine.LiveTickInterval);

        /// <summary>The collector's own STATIC reader of this cadence: a method of the collector type taking an
        /// <c>IConfiguration?</c> and returning the TimeSpan the collector would run at with that configuration (its floor,
        /// clamp and fallback applied, the same code its constructor uses). The collection report computes the effective
        /// value and the overridden flag from it, in the command line and in a running host (gate G-3, rows K4r-1..3).
        /// Null for a cadence held in a constant. Guard: CollectionReportTests.Every_keyed_declaration_has_a_static_reader.</summary>
        public string? ConfiguredReader { get; set; }

        /// <summary>For <see cref="CostClass.Unmeasured"/>: the queue item that measures it.</summary>
        public string? MeasureItem { get; set; }

        /// <summary>One fixed sentence the collection report carries beside the row, or null.</summary>
        public string? Note { get; set; }
    }

    /// <summary>The declarations, read by reflection from this assembly: the ONE list the collection report and the census
    /// share (generation rule 2a). Guard: CollectorCadenceCensusTests.The_registry_holds_every_declaration_in_the_source.</summary>
    public static class CollectorCadenceRegistry
    {
        public sealed record Entry(Type Type, CollectorCadenceAttribute Cadence);

        private static readonly Lazy<IReadOnlyList<Entry>> AllLazy = new(Load);

        /// <summary>Every declaration, ordered by type name then declaration name.</summary>
        public static IReadOnlyList<Entry> All => AllLazy.Value;

        private static IReadOnlyList<Entry> Load()
        {
            Type?[] types;
            try { types = typeof(CollectorCadenceRegistry).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            return types.Where(t => t is not null)
                .SelectMany(t => t!.GetCustomAttributes<CollectorCadenceAttribute>(inherit: false).Select(a => new Entry(t!, a)))
                .OrderBy(e => e.Type.FullName, StringComparer.Ordinal)
                .ThenBy(e => e.Cadence.Name, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>The running cadence of <paramref name="entry"/> read from <paramref name="instance"/> (its
        /// <see cref="CollectorCadenceAttribute.EffectiveMember"/>), or null when there is no instance or no such member.</summary>
        public static TimeSpan? Running(Entry entry, object? instance)
        {
            if (instance is null) return null;
            var property = entry.Type.GetProperty(entry.Cadence.EffectiveMember,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            try { return property?.GetValue(instance) as TimeSpan?; }
            catch (TargetInvocationException) { return null; }
        }

        /// <summary>C2-18 (sweep 2026-11-23, A1-dev#9): whether <paramref name="instance"/>'s gate is open in this host: its
        /// <c>MayRunNow</c> property, read by reflection as <see cref="Running"/> reads the EffectiveMember. Null when there is
        /// no instance or no such bool member (the report then keeps its text). The read is the gate's own: it may call the
        /// engine's OnDeferred or OnResumed hook only on a flip, the same flip the engine's next tick would see.
        /// Tests: CollectionReportTests.S17c_a_collector_whose_gate_is_closed_stands_down_in_this_host, S17f_*.</summary>
        public static bool? GateOpen(Entry entry, object? instance)
        {
            if (instance is null) return null;
            var property = entry.Type.GetProperty("MayRunNow", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property is null || property.PropertyType != typeof(bool)) return null;
            try { return (bool?)property.GetValue(instance); }
            catch (TargetInvocationException) { return null; }
        }

        /// <summary>The cadence <paramref name="entry"/>'s collector would run at with <paramref name="configuration"/>, read
        /// by its own static reader (<see cref="CollectorCadenceAttribute.ConfiguredReader"/>), or null when it names none.</summary>
        public static TimeSpan? Configured(Entry entry, Microsoft.Extensions.Configuration.IConfiguration? configuration)
        {
            if (entry.Cadence.ConfiguredReader is not { } name) return null;
            var method = entry.Type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                new[] { typeof(Microsoft.Extensions.Configuration.IConfiguration) });
            if (method is null || method.ReturnType != typeof(TimeSpan)) return null;
            try { return (TimeSpan?)method.Invoke(null, new object?[] { configuration }); }
            catch (TargetInvocationException) { return null; }
        }
    }
}
