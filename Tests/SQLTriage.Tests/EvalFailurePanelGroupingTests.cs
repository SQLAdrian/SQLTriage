/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// <see cref="EvalFailureGroups.Group"/>, one case per input shape of the lane's shape table (lane
    /// eval-failure-panel-groups-by-server-and-cause, 2026-11-16; rows S2-S14b, S16 and S17-S20, plus conservation).
    /// The panel that renders the groups is proved by <see cref="EvalFailurePanelGroupedRenderTests"/>.
    ///
    /// <para>BO is the engine's own back-off sentence, read from its constant. LR and TO are P4-SHAPED texts
    /// (<c>ExceptionTypeName: sentence</c>) written here; they are not output of DescribeEvaluationFailure. The house
    /// sentences of S17-S20 ARE its output, one call per record (<see cref="House"/>), because the producer gives
    /// every call its own reference and a hand-written text would hide that (gate round 1, G1).</para>
    /// </summary>
    public class EvalFailurePanelGroupingTests
    {
        private const string BO = AlertEvaluationService.BreakerBackOffReason;
        private const string Sep = " Last error: ";
        private const string LR = "SqlException: Login was refused for the monitoring account";
        private const string TO = "TaskCanceledException: The check timed out before the server answered";

        private static readonly DateTime T0 = new(2026, 11, 15, 8, 0, 0, DateTimeKind.Utc);

        private static AlertEvalFailure F(string alert, string server, string? summary, int minute = 0, int checks = 1) =>
            new(alert, server, T0.AddMinutes(minute + 30), summary!) { FirstFailureUtc = T0.AddMinutes(minute), FailureCount = checks };

        /// <summary>A record as an old store file loads it: no FirstFailureUtc.</summary>
        private static AlertEvalFailure Unstamped(string alert, string server, string? summary) =>
            new(alert, server, T0, summary!);

        private static List<AlertEvalFailure> Many(int count, string server, Func<int, string?> summary, string prefix = "a") =>
            Enumerable.Range(1, count).Select(i => F($"{prefix}{i:00}", server, summary(i), minute: i)).ToList();

        [Fact]
        public void S2_One_failure_is_one_group_naming_its_cause()
        {
            var g = Assert.Single(EvalFailureGroups.Group(new[] { F("a01", "SRV-A", LR) }));

            Assert.Equal("SRV-A", g.ServerName);
            Assert.False(g.IsBackOff);
            Assert.Equal(LR, g.Cause);
            Assert.Null(g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.Single(g.Members);
        }

        [Fact]
        public void S3_Seventy_three_in_back_off_with_one_last_error_are_one_group()
        {
            var g = Assert.Single(EvalFailureGroups.Group(Many(73, "SRV-A", _ => BO + Sep + LR)));

            Assert.True(g.IsBackOff);
            Assert.Equal(BO, g.Cause);
            Assert.Equal(LR, g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.Equal(73, g.Members.Count);
            Assert.Equal(T0.AddMinutes(1), g.FailingSinceUtc);
        }

        [Fact]
        public void S4_Six_with_a_last_error_and_sixty_seven_without_are_one_group()
        {
            var input = Many(73, "SRV-A", i => i <= 6 ? BO + Sep + LR : BO);
            var g = Assert.Single(EvalFailureGroups.Group(input));

            Assert.True(g.IsBackOff);
            Assert.Equal(BO, g.Cause);
            Assert.Equal(LR, g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.Equal(73, g.Members.Count);
            Assert.DoesNotContain(g.Members, m => EvalFailureGroups.ShowsOwnSummary(g, m));
        }

        [Fact]
        public void S5_Back_off_with_no_last_error_carries_none()
        {
            var g = Assert.Single(EvalFailureGroups.Group(Many(5, "SRV-A", _ => BO)));

            Assert.True(g.IsBackOff);
            Assert.Equal(BO, g.Cause);
            Assert.Null(g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.DoesNotContain(g.Members, m => EvalFailureGroups.ShowsOwnSummary(g, m));
        }

        [Fact]
        public void S6_Two_servers_in_back_off_are_two_groups()
        {
            var input = Many(10, "SRV-A", _ => BO).Concat(Many(4, "SRV-B", _ => BO, prefix: "b")).ToList();
            var groups = EvalFailureGroups.Group(input);

            Assert.Equal(2, groups.Count);
            Assert.All(groups, g => Assert.True(g.IsBackOff));
            Assert.Equal(10, groups.Single(g => g.ServerName == "SRV-A").Members.Count);
            Assert.Equal(4, groups.Single(g => g.ServerName == "SRV-B").Members.Count);
        }

        [Fact]
        public void S7_Back_off_and_another_cause_on_one_server_are_two_groups()
        {
            var input = Many(3, "SRV-A", _ => BO + Sep + LR).Concat(Many(2, "SRV-A", _ => TO, prefix: "t")).ToList();
            var groups = EvalFailureGroups.Group(input);

            Assert.Equal(2, groups.Count);
            var backOff = groups.Single(g => g.IsBackOff);
            var other = groups.Single(g => !g.IsBackOff);
            Assert.Equal(3, backOff.Members.Count);
            Assert.Equal(LR, backOff.LastError);
            Assert.Equal(2, other.Members.Count);
            Assert.Equal(TO, other.Cause);
            Assert.Null(other.LastError);
        }

        [Fact]
        public void S8_The_last_error_shown_is_the_one_most_members_carry()
        {
            // The member that failed FIRST carries TO; four carry LR. The row shows LR: most members, not the first.
            var input = new[]
            {
                F("a00", "SRV-A", BO + Sep + TO, minute: 0),
                F("a01", "SRV-A", BO + Sep + LR, minute: 1),
                F("a02", "SRV-A", BO + Sep + LR, minute: 2),
                F("a03", "SRV-A", BO + Sep + LR, minute: 3),
                F("a04", "SRV-A", BO + Sep + LR, minute: 4),
                F("a05", "SRV-A", BO + Sep + TO, minute: 5),
            };
            var g = Assert.Single(EvalFailureGroups.Group(input));

            Assert.Equal(LR, g.LastError);
            Assert.Equal(1, g.OtherLastErrorCount);
            Assert.Equal(new[] { "a00", "a05" }, g.Members.Where(m => EvalFailureGroups.ShowsOwnSummary(g, m)).Select(m => m.AlertId));
        }

        [Fact]
        public void S8b_A_tie_goes_to_the_last_error_whose_carrier_failed_first()
        {
            var input = new[]
            {
                F("a00", "SRV-A", BO + Sep + TO, minute: 0),
                F("a01", "SRV-A", BO + Sep + LR, minute: 1),
                F("a02", "SRV-A", BO + Sep + TO, minute: 2),
                F("a03", "SRV-A", BO + Sep + LR, minute: 3),
                F("a04", "SRV-A", BO + Sep + TO, minute: 4),
                F("a05", "SRV-A", BO + Sep + LR, minute: 5),
            };
            var g = Assert.Single(EvalFailureGroups.Group(input));

            Assert.Equal(TO, g.LastError);
            Assert.Equal(1, g.OtherLastErrorCount);
        }

        [Fact]
        public void S9_Server_names_that_differ_only_by_case_are_one_group()
        {
            var g = Assert.Single(EvalFailureGroups.Group(new[] { F("a02", "srv-a", LR, minute: 2), F("a01", "SRV-A", LR, minute: 1) }));

            Assert.Equal(2, g.Members.Count);
            Assert.Equal("SRV-A", g.ServerName);   // the first member in Members order, not the first in the input
        }

        [Fact]
        public void S10_The_same_cause_on_two_servers_is_two_groups_in_server_order()
        {
            var input = new[] { F("a01", "SRV-B", LR), F("a02", "SRV-B", LR), F("a01", "SRV-A", LR), F("a02", "SRV-A", LR) };
            var groups = EvalFailureGroups.Group(input);

            Assert.Equal(new[] { "SRV-A", "SRV-B" }, groups.Select(g => g.ServerName));
            Assert.All(groups, g => Assert.Equal(2, g.Members.Count));
            Assert.All(groups, g => Assert.Equal(LR, g.Cause));
        }

        [Fact]
        public void S11_No_free_query_slot_is_an_ordinary_cause()
        {
            var groups = EvalFailureGroups.Group(new[] { F("a01", "SRV-A", AlertEvaluationService.NoSlotReason), F("a02", "SRV-A", LR) });

            Assert.Equal(2, groups.Count);
            Assert.All(groups, g => Assert.False(g.IsBackOff));
            Assert.Contains(groups, g => g.Cause == AlertEvaluationService.NoSlotReason);
            Assert.Contains(groups, g => g.Cause == LR);
        }

        [Fact]
        public void S12_Failing_since_is_the_earliest_stamped_time_and_default_only_when_none_is_stamped()
        {
            var mixed = Assert.Single(EvalFailureGroups.Group(new[]
            {
                Unstamped("a01", "SRV-A", LR), F("a02", "SRV-A", LR, minute: 5), F("a03", "SRV-A", LR, minute: 2),
            }));
            Assert.Equal(3, mixed.Members.Count);
            Assert.Equal(T0.AddMinutes(2), mixed.FailingSinceUtc);

            var none = Assert.Single(EvalFailureGroups.Group(new[] { Unstamped("a01", "SRV-A", LR), Unstamped("a02", "SRV-A", LR) }));
            Assert.Equal(default(DateTime), none.FailingSinceUtc);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void S13_A_record_with_no_reason_is_its_own_group_and_still_names_a_cause(string? summary)
        {
            var groups = EvalFailureGroups.Group(new[] { F("a01", "SRV-A", summary), F("a02", "SRV-A", LR) });

            Assert.Equal(2, groups.Count);
            var blank = groups.Single(g => g.Members.Any(m => m.AlertId == "a01"));
            Assert.False(blank.IsBackOff);
            Assert.Equal(EvalFailureGroups.NoReasonRecorded, blank.Cause);
            Assert.Single(blank.Members);
            Assert.False(EvalFailureGroups.ShowsOwnSummary(blank, blank.Members[0]));
        }

        [Fact]
        public void S14_Back_off_text_that_continues_with_something_else_is_back_off_with_no_last_error()
        {
            var odd = BO + " The breaker note changed shape.";
            var g = Assert.Single(EvalFailureGroups.Group(new[] { F("a01", "SRV-A", odd), F("a02", "SRV-A", BO, minute: 1) }));

            Assert.True(g.IsBackOff);
            Assert.Equal(BO, g.Cause);
            Assert.Null(g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.True(EvalFailureGroups.ShowsOwnSummary(g, g.Members.Single(m => m.AlertId == "a01")));
            Assert.False(EvalFailureGroups.ShowsOwnSummary(g, g.Members.Single(m => m.AlertId == "a02")));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void S14b_A_separator_followed_by_nothing_carries_no_last_error(string tail)
        {
            var g = Assert.Single(EvalFailureGroups.Group(new[] { F("a01", "SRV-A", BO + Sep + tail) }));

            Assert.True(g.IsBackOff);
            Assert.Null(g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.False(EvalFailureGroups.ShowsOwnSummary(g, g.Members[0]));
        }

        /// <summary>
        /// The REAL producer's text for an exception with no fix hint and no product THROW sentence: the type name and
        /// the house sentence, with a new reference on every call. Fails here, by name, if the producer stops wording
        /// this exception that way, so S17-S20 can never pass on a fixture the producer does not send.
        /// </summary>
        private static string House(Exception ex)
        {
            var text = AlertEvaluationService.DescribeEvaluationFailure(ex);
            Assert.True(SafeErrorText.IsHouseSentence(text.Substring(SafeErrorText.TypedPrefixLength(text))),
                "DescribeEvaluationFailure no longer words this exception with the house sentence: " + text);
            return text;
        }

        private static string HouseIoe() => House(new InvalidOperationException("x"));

        private static string HouseTimeout() => House(new TimeoutException("x"));

        /// <summary>What a row shows when its members' house sentences differ only by reference.</summary>
        private static string PerAlert(string typeName) =>
            typeName + ": " + string.Format(SafeErrorText.HouseSentenceFormat, EvalFailureGroups.ReferencePerAlertWords);

        [Fact]
        public void S17_House_sentences_that_differ_only_by_reference_are_one_group()
        {
            var input = Many(5, "SRV-A", _ => HouseIoe());
            Assert.Equal(5, input.Select(f => f.ErrorSummary).Distinct(StringComparer.Ordinal).Count());   // the premise: one reference per call

            var g = Assert.Single(EvalFailureGroups.Group(input));

            Assert.False(g.IsBackOff);
            Assert.Equal(PerAlert("InvalidOperationException"), g.Cause);
            Assert.Equal(5, g.Members.Count);
            // Each member's reference is the operator's pointer into the log, and the row does not show it.
            Assert.All(g.Members, m => Assert.True(EvalFailureGroups.ShowsOwnSummary(g, m)));
        }

        [Fact]
        public void S17b_One_house_sentence_is_shown_verbatim_and_not_repeated()
        {
            var text = HouseIoe();
            var g = Assert.Single(EvalFailureGroups.Group(new[] { F("a01", "SRV-A", text) }));

            Assert.Equal(text, g.Cause);
            Assert.False(EvalFailureGroups.ShowsOwnSummary(g, g.Members[0]));
        }

        [Fact]
        public void S17c_House_sentences_of_two_exception_types_are_two_groups()
        {
            var input = Many(2, "SRV-A", _ => HouseIoe()).Concat(Many(2, "SRV-A", _ => HouseTimeout(), prefix: "t")).ToList();
            var groups = EvalFailureGroups.Group(input);

            Assert.Equal(2, groups.Count);
            Assert.All(groups, g => Assert.Equal(2, g.Members.Count));
            Assert.Contains(groups, g => g.Cause == PerAlert("InvalidOperationException"));
            Assert.Contains(groups, g => g.Cause == PerAlert("TimeoutException"));
        }

        [Fact]
        public void S18_Back_off_last_errors_that_differ_only_by_reference_are_one_last_error()
        {
            var g = Assert.Single(EvalFailureGroups.Group(Many(4, "SRV-A", _ => BO + Sep + HouseIoe())));

            Assert.True(g.IsBackOff);
            Assert.Equal(BO, g.Cause);
            Assert.Equal(PerAlert("InvalidOperationException"), g.LastError);
            Assert.Equal(0, g.OtherLastErrorCount);
            Assert.All(g.Members, m => Assert.True(EvalFailureGroups.ShowsOwnSummary(g, m)));
        }

        [Fact]
        public void S18b_House_last_errors_count_as_one_against_a_constant_last_error()
        {
            var input = Many(3, "SRV-A", _ => BO + Sep + HouseIoe()).Concat(Many(2, "SRV-A", _ => BO + Sep + LR, prefix: "l")).ToList();
            var g = Assert.Single(EvalFailureGroups.Group(input));

            Assert.Equal(PerAlert("InvalidOperationException"), g.LastError);   // three members against two
            Assert.Equal(1, g.OtherLastErrorCount);
            Assert.All(g.Members, m => Assert.True(EvalFailureGroups.ShowsOwnSummary(g, m)));
        }

        [Fact]
        public void S19_A_constant_text_groups_verbatim_as_before()
        {
            // A product THROW sentence is constant text: the engine's own table, behind the type prefix the producer writes.
            var constant = "SqlException: " + AlertEvaluationService.ProductThrowSentences[50005];
            var g = Assert.Single(EvalFailureGroups.Group(Many(3, "SRV-A", _ => constant)));

            Assert.Equal(constant, g.Cause);
            Assert.Equal(3, g.Members.Count);
            Assert.DoesNotContain(g.Members, m => EvalFailureGroups.ShowsOwnSummary(g, m));
        }

        [Fact]
        public void S20_A_text_that_only_looks_like_the_house_sentence_is_grouped_by_its_exact_text()
        {
            const string type = "InvalidOperationException: ";
            var upperOne = type + string.Format(SafeErrorText.HouseSentenceFormat, "ABCDEF12");   // upper-case hex
            var upperTwo = type + string.Format(SafeErrorText.HouseSentenceFormat, "ABCDEF13");
            var shortRef = type + string.Format(SafeErrorText.HouseSentenceFormat, "abc1234");    // seven characters
            var noRef = type + string.Format(SafeErrorText.HouseSentenceFormat, string.Empty);    // no reference at all
            var input = new[]
            {
                F("a01", "SRV-A", HouseIoe()), F("a02", "SRV-A", HouseIoe()),
                F("a03", "SRV-A", upperOne), F("a04", "SRV-A", upperTwo), F("a05", "SRV-A", shortRef), F("a06", "SRV-A", noRef),
            };
            var groups = EvalFailureGroups.Group(input);

            Assert.Equal(5, groups.Count);
            Assert.Equal(2, groups.Single(g => g.Cause == PerAlert("InvalidOperationException")).Members.Count);
            foreach (var lookAlike in new[] { upperOne, upperTwo, shortRef, noRef })
            {
                var g = groups.Single(x => x.Cause == lookAlike);
                Assert.Single(g.Members);
                Assert.False(EvalFailureGroups.ShowsOwnSummary(g, g.Members[0]));
            }
        }

        /// <summary>G2 (f): members are in failing-since order, not alert-id order.</summary>
        [Fact]
        public void Members_are_ordered_by_first_failure_then_alert_id()
        {
            var input = new[]
            {
                F("a01", "SRV-A", LR, minute: 2), F("a02", "SRV-A", LR, minute: 1), F("a03", "SRV-A", LR, minute: 0),
                F("a05", "SRV-A", LR, minute: 1), F("a04", "SRV-A", LR, minute: 1),
            };
            var g = Assert.Single(EvalFailureGroups.Group(input));

            Assert.Equal(new[] { "a03", "a02", "a04", "a05", "a01" }, g.Members.Select(m => m.AlertId));
        }

        /// <summary>G2 (g): the cause is compared trimmed, so white space around a reason does not split a group.</summary>
        [Fact]
        public void Reasons_that_differ_only_by_outer_white_space_are_one_group()
        {
            var g = Assert.Single(EvalFailureGroups.Group(new[] { F("a01", "SRV-A", "  " + LR + " "), F("a02", "SRV-A", LR, minute: 1) }));

            Assert.Equal(2, g.Members.Count);
            Assert.Equal(LR, g.Cause);
            Assert.DoesNotContain(g.Members, m => EvalFailureGroups.ShowsOwnSummary(g, m));
        }

        [Fact]
        public void S16_Group_order_and_content_do_not_depend_on_the_input_order()
        {
            var input = new List<AlertEvalFailure>
            {
                F("a1", "SRV-A", BO + Sep + LR, minute: 3),
                F("a2", "SRV-A", BO, minute: 4),
                F("a3", "SRV-A", TO, minute: 1),
                F("a4", "SRV-B", LR, minute: 2),
                F("a5", "srv-c", LR, minute: 6),     // the S9 pair: one alert id, one time, two spellings of the server
                F("a5", "SRV-C", LR, minute: 6),
                Unstamped("a6", "SRV-D", AlertEvaluationService.NoSlotReason),
            };
            var reversed = Enumerable.Reverse(input).ToList();
            var rotated = input.Skip(3).Concat(input.Take(3)).ToList();

            var expected = Describe(EvalFailureGroups.Group(input));
            Assert.Equal(expected, Describe(EvalFailureGroups.Group(reversed)));
            Assert.Equal(expected, Describe(EvalFailureGroups.Group(rotated)));

            // Failing-since first (an unstamped group sorts first), then server, then cause.
            var groups = EvalFailureGroups.Group(reversed);
            Assert.Equal(new[] { "SRV-D", "SRV-A", "SRV-B", "SRV-A", "SRV-C" }, groups.Select(g => g.ServerName));
            Assert.Equal(new[] { false, false, false, true, false }, groups.Select(g => g.IsBackOff));
            Assert.Equal(groups.Count, groups.Select(g => g.Key).Distinct(StringComparer.Ordinal).Count());
        }

        [Fact]
        public void Members_sum_to_the_input_count_and_no_record_appears_twice()
        {
            var input = Many(10, "SRV-A", i => i % 2 == 0 ? BO + Sep + LR : BO)
                .Concat(Many(4, "SRV-B", _ => BO + Sep + TO, prefix: "b"))
                .Concat(Many(3, "srv-a", _ => TO, prefix: "t"))
                .Concat(new[] { F("n1", "SRV-A", null), F("n2", "SRV-B", "  "), Unstamped("u1", "SRV-C", LR) })
                .ToList();
            var groups = EvalFailureGroups.Group(input);

            Assert.Equal(input.Count, groups.Sum(g => g.Members.Count));
            var seen = groups.SelectMany(g => g.Members).ToList();
            Assert.Equal(input.Count, seen.Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.All(input, f => Assert.Contains(seen, m => ReferenceEquals(m, f)));
            Assert.All(groups, g => Assert.False(string.IsNullOrWhiteSpace(g.Cause)));
        }

        [Fact]
        public void No_failures_is_no_groups()
        {
            Assert.Empty(EvalFailureGroups.Group(Array.Empty<AlertEvalFailure>()));
        }

        private static List<string> Describe(IReadOnlyList<EvalFailureGroup> groups) =>
            groups.Select(g => string.Join("|", g.Key, g.ServerName, g.IsBackOff, g.Cause, g.LastError ?? "<none>", g.OtherLastErrorCount,
                g.FailingSinceUtc.ToString("o"), string.Join(",", g.Members.Select(m => m.AlertId + "@" + m.ServerName)))).ToList();
    }
}
