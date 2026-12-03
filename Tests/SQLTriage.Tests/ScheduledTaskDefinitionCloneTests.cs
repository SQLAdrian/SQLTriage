/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT I-4 (lane sched-multi-target, 2026-09-25): every copy of a task definition copies
    /// every stored field. The page's edit clone used to copy fields by hand, so a field missing
    /// there was silently lost on edit; it now calls <c>ScheduledTaskDefinition.Clone()</c>.
    ///
    /// <para><b>A census from STRUCTURE, not from characters.</b> The property set is enumerated from
    /// the store's own JSON contract (<c>ScheduledTaskDefinitionService.JsonOptions</c> with a
    /// <see cref="DefaultJsonTypeInfoResolver"/>), recursing into the option classes, so a new
    /// serialised field on any of them joins the population with no edit here. Each one is set to a
    /// non-default value on its own, cloned, and the clone must serialise identically and share no
    /// mutable object with the original. The two stored target fields are set as ONE consistent
    /// pair through <c>Targets</c> (the write rule), never independently.</para>
    /// </summary>
    public class ScheduledTaskDefinitionCloneTests
    {
        private static readonly JsonSerializerOptions Contract =
            new(ScheduledTaskDefinitionService.JsonOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

        private static readonly HashSet<string> TargetPair = new(StringComparer.Ordinal) { "serverName", "serverNames" };

        private static string Json(ScheduledTaskDefinition d) =>
            JsonSerializer.Serialize(d, ScheduledTaskDefinitionService.JsonOptions);

        /// <summary>The SERIALISED properties of a type in the store's contract. The resolver also lists a
        /// [JsonIgnore] member (MEASURED 2026-09-25: "targets" is listed), with no getter, so it is never
        /// written; a member with no getter is not part of what the file holds and is left out here.</summary>
        private static IEnumerable<JsonPropertyInfo> Serialised(Type t) =>
            Contract.GetTypeInfo(t).Properties.Where(p => p.Get != null);

        /// <summary>One settable leaf of the serialised contract: its dotted JSON path, and how to set a
        /// non-default value on it in a FRESH definition.</summary>
        private sealed record Leaf(string Path, Action<ScheduledTaskDefinition> SetNonDefault);

        private static List<Leaf> Leaves()
        {
            var leaves = new List<Leaf>();
            foreach (var p in Serialised(typeof(ScheduledTaskDefinition)))
            {
                if (TargetPair.Contains(p.Name)) continue;   // set as a pair, below
                if (IsOptionClass(p.PropertyType))
                {
                    var outer = p;
                    foreach (var inner in Serialised(p.PropertyType))
                    {
                        var i = inner;
                        leaves.Add(new Leaf($"{outer.Name}.{i.Name}", d =>
                        {
                            var owner = outer.Get!(d)!;
                            i.Set!(owner, NonDefault(i.PropertyType, i.Get!(owner), i.Name));
                        }));
                    }
                    continue;
                }
                var top = p;
                leaves.Add(new Leaf(top.Name, d => top.Set!(d, NonDefault(top.PropertyType, top.Get!(d), top.Name))));
            }
            foreach (var t in new[]
            {
                TaskTargets.All(),
                TaskTargets.One(@"SRVA\INST"),
                TaskTargets.Chosen(new[] { @"SRVA\INST", @"SRVB\INST" }),
                TaskTargets.Chosen(Array.Empty<string>()),
            })
            {
                var targets = t;
                leaves.Add(new Leaf($"serverName+serverNames = {targets}", d => d.Targets = targets));
            }
            return leaves;
        }

        private static bool IsOptionClass(Type t) =>
            t.IsClass && t != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(t)
            && t.Namespace == typeof(ScheduledTaskDefinition).Namespace;

        private static object NonDefault(Type t, object? current, string name)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            if (u == typeof(string)) return "specimen-" + name;
            if (u == typeof(bool)) return !(current is bool b && b);
            if (u == typeof(int)) return (current is int n && n == 7) ? 8 : 7;
            if (u == typeof(DateTime)) return new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            if (u.IsEnum)
            {
                foreach (var v in Enum.GetValues(u))
                    if (!Equals(v, current)) return v;
                return Enum.ToObject(u, 99);   // a one-value enum (ReportKind): an undefined value still round-trips
            }
            if (u == typeof(List<string>)) return new List<string> { "specimen-a", "specimen-b" };
            throw new InvalidOperationException(
                $"The clone census has no non-default specimen for '{name}' of type {t}. A new serialised field of a "
                + "new type: add a specimen to NonDefault, then check Clone() copies it.");
        }

        /// <summary>Every problem a clone function has, one line per leaf.</summary>
        private static List<string> Problems(Func<ScheduledTaskDefinition, ScheduledTaskDefinition> clone)
        {
            var problems = new List<string>();
            foreach (var leaf in Leaves())
            {
                var original = new ScheduledTaskDefinition();
                leaf.SetNonDefault(original);
                var before = Json(original);

                var copy = clone(original);
                if (Json(copy) != before) problems.Add($"{leaf.Path}: not copied");
                foreach (var shared in SharedMutable(original, copy, ""))
                    problems.Add($"{leaf.Path}: shares {shared} with the original");
            }
            return problems;
        }

        /// <summary>Paths of reference-typed, non-string serialised values the two objects share.</summary>
        private static IEnumerable<string> SharedMutable(object a, object b, string prefix)
        {
            foreach (var p in Serialised(a.GetType()))
            {
                if (p.PropertyType.IsValueType || p.PropertyType == typeof(string)) continue;
                var va = p.Get!(a);
                var vb = p.Get!(b);
                if (va == null || vb == null) continue;
                if (ReferenceEquals(va, vb)) { yield return prefix + p.Name; continue; }
                if (IsOptionClass(p.PropertyType))
                    foreach (var s in SharedMutable(va, vb, prefix + p.Name + ".")) yield return s;
            }
        }

        [Fact]
        public void The_census_sees_the_whole_serialised_contract_including_the_private_target_pair()
        {
            var names = Serialised(typeof(ScheduledTaskDefinition)).Select(p => p.Name).ToList();
            Assert.Contains("serverName", names);    // private [JsonInclude]
            Assert.Contains("serverNames", names);   // private [JsonInclude]
            Assert.DoesNotContain("targets", names); // the typed property is [JsonIgnore]: listed, no getter, never written
            var all = Contract.GetTypeInfo(typeof(ScheduledTaskDefinition)).Properties;
            Assert.Null(Assert.Single(all, p => p.Name == "targets").Get);
            // Liveness floor, not a pin: the base model had 15 top-level keys (brief M13) and 5 option leaves
            // in TaskSchedule alone.
            Assert.True(names.Count >= 16, $"only {names.Count} top-level properties seen: {string.Join(", ", names)}");
            var leaves = Leaves();
            Assert.Contains(leaves, l => l.Path == "report.recipients");
            Assert.Contains(leaves, l => l.Path == "schedule.intervalMinutes");
            Assert.Contains(leaves, l => l.Path == "restoreVerify.maxDatabasesPerRun");
        }

        [Fact]
        public void Every_specimen_moves_the_serialised_form_so_no_leaf_passes_vacuously()
        {
            foreach (var leaf in Leaves())
            {
                var d = new ScheduledTaskDefinition();
                var baseline = d.Clone();   // same Id and timestamps
                leaf.SetNonDefault(d);
                if (leaf.Path.StartsWith("serverName+serverNames = All", StringComparison.Ordinal)) continue;   // All IS the default
                Assert.True(Json(d) != Json(baseline), $"{leaf.Path}: the specimen did not change the JSON");
            }
        }

        [Fact]
        public void Clone_copies_every_serialised_field_and_shares_no_mutable_object()
        {
            var problems = Problems(d => d.Clone());
            Assert.True(problems.Count == 0, "Clone() is incomplete:\n" + string.Join("\n", problems));
        }

        [Fact]
        public void Clone_preserves_Targets_by_value()
        {
            var d = new ScheduledTaskDefinition { Targets = TaskTargets.Chosen(new[] { @"SRVA\INST", @"SRVB\INST" }) };
            var c = d.Clone();
            Assert.Equal(d.Targets, c.Targets);
            c.Targets = TaskTargets.One(@"SRVC\INST");
            Assert.Equal(TaskTargets.Chosen(new[] { @"SRVA\INST", @"SRVB\INST" }), d.Targets);   // the original is untouched
        }

        // ── negative controls: the census must catch a clone that skips or shares one property ──

        [Fact]
        public void Negative_control_a_clone_that_skips_one_property_is_caught()
        {
            var problems = Problems(d =>
            {
                var c = d.Clone();
                c.Description = new ScheduledTaskDefinition().Description;   // "forgot" description
                return c;
            });
            Assert.Contains(problems, p => p.StartsWith("description: not copied", StringComparison.Ordinal));
            Assert.Single(problems);
        }

        [Fact]
        public void Negative_control_a_clone_that_shares_the_recipient_list_is_caught()
        {
            var problems = Problems(d =>
            {
                var c = d.Clone();
                c.Report.Recipients = d.Report.Recipients;
                return c;
            });
            Assert.Contains(problems, p => p.Contains("shares report.recipients", StringComparison.Ordinal));
        }

        [Fact]
        public void Negative_control_a_clone_that_drops_the_chosen_list_is_caught()
        {
            var problems = Problems(d =>
            {
                var c = d.Clone();
                if (!d.Targets.AllEnabled && d.Targets.Servers.Count > 1) c.Targets = TaskTargets.Chosen(d.Targets.Servers.Take(1));
                return c;
            });
            Assert.Contains(problems, p => p.StartsWith("serverName+serverNames = Chosen([SRVA", StringComparison.Ordinal));
        }
    }
}
