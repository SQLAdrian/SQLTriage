/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I1 (lane bundle-u8-lan-sign-in, member 1): the refusal body and the sign-in page's
    /// <c>signin_required</c> sentence come from <see cref="SignInRule"/>, and on a shipped host
    /// (LoopbackRequiresLocalAdministrator) they are Adrian's approved texts 1 and 2 of 2026-11-24, word
    /// for word, and promise no loopback admission. The literals below are copied from the decision file
    /// The wire is proved by InteractiveAppAdmissionTests.A_refused_non_page_request_on_a_shipped_host_reads_the_host_aware_body
    /// and the page by SqlTriageAuthLoginPageTests.SigninRequired_on_a_shipped_host_reads_the_host_aware_sentence.
    /// </summary>
    public class SignInRuleTests
    {
        private const string ApprovedText1 =
            "SQLTriage requires sign-in. Open /auth/login in a browser on this address and sign in. On the server itself, a member of its Administrators group can sign in with Windows there.";

        private const string ApprovedText2 =
            "SQLTriage needs you to sign in before it will open. Pick a sign-in method below. On the server itself, a member of its Administrators group can sign in with Windows.";

        /// <summary>Approved text 2b (Adrian 2026-11-24 ~19:0x): the page offers no sign-in method.</summary>
        private const string ApprovedText2b =
            "SQLTriage needs you to sign in before it will open. On the server itself, a member of its Administrators group can sign in with Windows.";

        [Fact]
        public void RefusalBody_true_flag_is_the_approved_text()
            => Assert.Equal(ApprovedText1, SignInRule.RefusalBody(true));

        [Fact]
        public void SignInRequiredSentence_true_flag_is_the_approved_text()
            => Assert.Equal(ApprovedText2, SignInRule.SignInRequiredSentence(true, anyMethodOffered: true));

        [Fact]
        public void SignInRequiredSentence_true_flag_with_no_method_offered_is_approved_text_2b()
        {
            Assert.Equal(ApprovedText2b, SignInRule.SignInRequiredSentence(true, anyMethodOffered: false));
            Assert.DoesNotContain("Pick a sign-in method below.", SignInRule.SignInRequiredSentence(false, anyMethodOffered: false), StringComparison.Ordinal);
        }

        [Fact]
        public void No_sentence_on_a_shipped_host_promises_loopback_admission()
        {
            foreach (var sentence in new[]
                     {
                         SignInRule.RefusalBody(true),
                         SignInRule.SignInRequiredSentence(true, anyMethodOffered: true),
                         SignInRule.SignInRequiredSentence(true, anyMethodOffered: false),
                         SignInRule.LoopbackLogClause(true),
                     })
            {
                foreach (var promise in new[] { "exempt", "unaffected", "admitted without sign-in" })
                    Assert.DoesNotContain(promise, sentence, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
