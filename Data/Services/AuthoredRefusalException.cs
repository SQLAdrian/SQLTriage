/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// INV-AUTH (lane handled-exception-text-in-results-and-api, build round 2, 2026-10-27). The base of an app-owned
    /// refusal whose <see cref="Exception.Message"/> is AUTHORED constant prose, shown unchanged to every caller through
    /// <see cref="SafeErrorText.AuthoredRefusals"/> (each concrete type is registered there by its exact type; this base
    /// never is).
    ///
    /// <para><b>The split.</b> A refusal that used to embed a path, an id, a count or a file's own header in its message
    /// now carries only the constant sentence; the facts measured at the throw go in <see cref="LogDetail"/>, which is
    /// write-only and reaches nothing but <see cref="ToString"/>. <see cref="SafeErrorText.Compose"/> logs
    /// <c>ex.ToString()</c> under the log reference, and so does every <c>log.Warning(ex, ...)</c>, so the operator still
    /// finds the facts in the log.</para>
    ///
    /// <para><b>Guards (real class names).</b> <c>AuthoredRefusalCensusTests</c> reads every construction of every
    /// registered type and goes red when a message argument is not constant; it also proves, by behaviour, that a
    /// registered refusal's text reaches a LAN caller and its LogDetail does not
    /// (<c>A_detailed_refusal_shows_its_sentence_and_keeps_its_detail_for_the_log</c>). <c>DataExceptionTextCensusTests</c>
    /// lists <see cref="ToString"/> as an allowed owner: any caller of an exception's ToString is a read site of its own.</para>
    /// </summary>
    public abstract class AuthoredRefusalException : Exception
    {
        private string? _logDetail;

        /// <summary>Every derived constructor passes CONSTANT text here (AuthoredRefusalCensusTests).</summary>
        protected AuthoredRefusalException(string message, Exception? inner) : base(message, inner) { }

        /// <summary>
        /// Facts measured at the throw (a path, an id, a count, a header). Write-only on purpose: the only reader is
        /// <see cref="ToString"/>, which every census already treats as exception text.
        /// </summary>
        public string? LogDetail { init => _logDetail = value; }

        /// <summary>The whole text for the LOG: the base text, then the measured facts.</summary>
        public override string ToString()
            => _logDetail is null ? base.ToString() : base.ToString() + Environment.NewLine + "Measured at the throw: " + _logDetail;
    }

    /// <summary>
    /// INV-AUTH (lane handled-exception-text-in-results-and-api, build round 3, 2026-10-27). A product sentence thrown
    /// where the product threw a plain <see cref="InvalidOperationException"/> with constant text ("SMTP host is not
    /// configured.") whose catch now composes it: it IS an InvalidOperationException (every catch of that type still
    /// catches it) and it is registered in <see cref="SafeErrorText.AuthoredRefusals"/>, so the sentence reaches every
    /// caller unchanged. Every construction passes constant text (<c>AuthoredRefusalCensusTests</c>); a measured fact
    /// (a server name) goes in <see cref="LogDetail"/>, which reaches only <see cref="ToString"/>, the log.
    /// <c>ComposedProductThrowCensusTests</c> finds every constant-text throw that reaches a composer, so a new site of
    /// the old shape goes red there.
    /// </summary>
    public sealed class AuthoredInvalidOperationException : InvalidOperationException
    {
        private string? _logDetail;

        /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
        public AuthoredInvalidOperationException(string message) : base(message) { }

        /// <summary>Facts measured at the throw; write-only, reaches only <see cref="ToString"/> (the log).</summary>
        public string? LogDetail { init => _logDetail = value; }

        /// <summary>The whole text for the LOG: the base text, then the measured facts (the same shape as the base class above).</summary>
        public override string ToString()
            => _logDetail is null ? base.ToString() : string.Concat(base.ToString(), Environment.NewLine, "Measured at the throw: ", _logDetail);
    }

    /// <summary>
    /// INV-AUTH (lane handled-exception-text-in-results-and-api, build round 4, 2026-10-28). GUIDANCE a person must act on,
    /// where the product threw a plain <see cref="ArgumentException"/> with constant text ("A reason is required to accept a
    /// finding.", "Passphrase must not be empty."): it IS an ArgumentException (every <c>catch (ArgumentException)</c> still
    /// catches it, and <see cref="ArgumentException.ParamName"/> is kept) and it is registered in
    /// <see cref="SafeErrorText.AuthoredRefusals"/>, so the sentence reaches every caller unchanged. The framework
    /// ArgumentException itself is never registered: other code throws it with outside text. Every construction passes
    /// constant text (<c>AuthoredRefusalCensusTests</c>); a measured fact (a word count) goes in <see cref="LogDetail"/>,
    /// which reaches only <see cref="ToString"/>, the log. <c>ComposedProductThrowCensusTests</c> finds every constant-text
    /// throw that reaches a composer, so a new site of the old shape goes red there.
    /// </summary>
    public sealed class AuthoredArgumentException : ArgumentException
    {
        private string? _logDetail;

        /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
        public AuthoredArgumentException(string message) : base(message) { }

        /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
        /// <param name="paramName">The parameter's name (nameof, a constant).</param>
        public AuthoredArgumentException(string message, string paramName) : base(message, paramName) { }

        /// <summary>Facts measured at the throw; write-only, reaches only <see cref="ToString"/> (the log).</summary>
        public string? LogDetail { init => _logDetail = value; }

        /// <summary>The whole text for the LOG: the base text, then the measured facts (the same shape as the classes above).</summary>
        public override string ToString()
            => _logDetail is null ? base.ToString() : string.Concat(base.ToString(), Environment.NewLine, "Measured at the throw: ", _logDetail);
    }

    /// <summary>
    /// INV-AUTH (build round 4, 2026-10-28). GUIDANCE about a file the operator picked, where the product threw a plain
    /// <see cref="FormatException"/> with constant text ("Missing salt in .lmcreds file."): it IS a FormatException (every
    /// <c>catch (FormatException)</c> still catches it) and it is registered in <see cref="SafeErrorText.AuthoredRefusals"/>.
    /// Every construction passes constant text (<c>AuthoredRefusalCensusTests</c>). No LogDetail: no site needs one.
    /// </summary>
    public sealed class AuthoredFormatException : FormatException
    {
        /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
        public AuthoredFormatException(string message) : base(message) { }
    }

    /// <summary>
    /// INV-AUTH (lane bundle-operator-error-text M4, critic C17, 2026-11-14). GUIDANCE about this EDITION, where the product
    /// threw a plain <see cref="NotSupportedException"/> with constant text ("Executive report generation is not included in
    /// this edition."): it IS a NotSupportedException (every catch of that type still catches it) and it is registered in
    /// <see cref="SafeErrorText.AuthoredRefusals"/>, so the sentence reaches every caller unchanged. The framework type
    /// itself is never registered. Every construction passes constant text (<c>AuthoredRefusalCensusTests</c>); a measured
    /// fact goes in <see cref="LogDetail"/>, which reaches only <see cref="ToString"/>, the log.
    /// <c>ComposedProductThrowCensusTests</c> reports plain throws that reach a composer.
    /// </summary>
    public sealed class AuthoredNotSupportedException : NotSupportedException
    {
        private string? _logDetail;

        /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
        public AuthoredNotSupportedException(string message) : base(message) { }

        /// <summary>Facts measured at the throw; write-only, reaches only <see cref="ToString"/> (the log).</summary>
        public string? LogDetail { init => _logDetail = value; }

        /// <summary>The whole text for the LOG: the base text, then the measured facts (the same shape as the classes above).</summary>
        public override string ToString()
            => _logDetail is null ? base.ToString() : string.Concat(base.ToString(), Environment.NewLine, "Measured at the throw: ", _logDetail);
    }
}
