/* In the name of God, the Merciful, the Compassionate */

using System;

namespace SQLTriage.Data
{
    // CENSUS SITE MARKERS. A census that asks "is this site allowed, and how is it classified" reads the answer
    // from a mark ON the site (by reflection over custom attribute data), never from a distant hand list. A new
    // site is marked where it is written; a renamed or moved site carries its mark with it. The readers:
    //   SpConfigureSiteAttribute       -> SQLTriage.Tests.SpConfigureNameCensusTests
    //   ReadsAssessmentStatusAttribute -> SQLTriage.Tests.AssessmentResultStatusReadCensusTests
    //   ReadsBuildStatusAttribute      -> SQLTriage.Tests.BuildStatusReadCensusTests
    // Both go through SQLTriage.Tests.CensusMarkers (the one shared reader). Every product census marker derives
    // from CensusSiteMarkAttribute. Its "why" string ships in the client DLL wherever its site compiles, so it is
    // plain prose for a DBA: no file path, lane, brief, critic or item code, date, or client name. Provenance goes
    // in a // comment above the mark. SQLTriage.Tests.CensusMarkerWhyTextTests reads every why of every type
    // derived from CensusSiteMarkAttribute and checks those tokens (a character TRIPWIRE, not the guarantee).

    /// <summary>
    /// Which compiled body a CLASS-level census mark stands for. A static field initializer compiles into the
    /// type initializer (<c>.cctor</c>) and Razor markup compiles into <c>BuildRenderTree</c>; neither can carry
    /// an attribute of its own, so the mark goes on the class and names the body.
    /// </summary>
    public enum CensusMarkTarget
    {
        /// <summary>The class's own members (its census decides what that means; see each census).</summary>
        Members = 0,

        /// <summary>The type initializer (<c>.cctor</c>): static field initializers and a static constructor.</summary>
        TypeInitializer = 1,

        /// <summary>A Razor component's markup (<c>BuildRenderTree</c>), marked with <c>@attribute [...]</c>.</summary>
        Markup = 2,
    }

    /// <summary>
    /// The family of product census markers. A marker derives from this so that
    /// <c>SQLTriage.Tests.CensusMarkerWhyTextTests</c> finds it by structure (its base type), not from a list.
    /// </summary>
    public abstract class CensusSiteMarkAttribute : Attribute
    {
        /// <summary>Class marks only: which compiled body the mark stands for.</summary>
        public CensusMarkTarget Target { get; set; }
    }

    /// <summary>How an sp_configure name site keeps the invariant (see <see cref="SpConfigureOptionNames"/>).</summary>
    public enum SpConfigureSiteKind
    {
        /// <summary>Calls TryExact (or the renderer's one helper that does): predicate (a).</summary>
        Exact,

        /// <summary>Calls CouldResolveTo (or a predicate built on it): predicate (b).</summary>
        Could,

        /// <summary>Every name it sees was already judged by the site named in <see cref="SpConfigureSiteAttribute.Gate"/>.</summary>
        Downstream,

        /// <summary>A hard-coded canonical name in a fixed statement; its literals are asserted known.</summary>
        FixedLiteral,

        /// <summary>Looks up an engine-reported row by exact name.</summary>
        EngineRead,

        /// <summary>Text only; keys nothing.</summary>
        Display,

        /// <summary>Keys on the procedure, never on a name: refuses EVERY sp_configure.</summary>
        NameAgnostic,
    }

    /// <summary>Which build profiles compile the site.</summary>
    public enum SpConfigureSiteProfile
    {
        /// <summary>Compiled in community and full.</summary>
        Both,

        /// <summary>Compiled in full only; the census reds a FullOnly mark it finds in a community build.</summary>
        FullOnly,
    }

    /// <summary>
    /// Classifies a product site keyed on an sp_configure option name. Read by
    /// <c>SQLTriage.Tests.SpConfigureNameCensusTests</c> (Part 1), which reds an unmarked site that loads a known
    /// option name, calls <c>get_ConfigName</c> or <c>RenderedConfigurationScan</c>. On a class, set
    /// <see cref="Target"/> to <see cref="CensusMarkTarget.TypeInitializer"/> or <see cref="CensusMarkTarget.Markup"/>.
    /// Mark ONE overload of an overloaded method: overloads share one census key.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Class,
        AllowMultiple = true, Inherited = false)]
    public sealed class SpConfigureSiteAttribute : CensusSiteMarkAttribute
    {
        public SpConfigureSiteAttribute(SpConfigureSiteKind kind, SpConfigureSiteProfile profile, string why)
        {
            Kind = kind;
            Profile = profile;
            Why = why;
        }

        public SpConfigureSiteKind Kind { get; }

        public SpConfigureSiteProfile Profile { get; }

        /// <summary>Plain prose; it ships in the client DLL.</summary>
        public string Why { get; }

        /// <summary>Downstream only: the census key of the MARKED site that judged every name this one sees
        /// (declaring type full name, '+' for a nested type, '.', member name; '..cctor' for a type initializer).</summary>
        public string? Gate { get; set; }
    }

    /// <summary>
    /// Allows a product member to read <c>AssessmentResult.Status</c> itself instead of calling
    /// <c>AssessmentResultClassifier.BucketOf</c>. Read by <c>SQLTriage.Tests.AssessmentResultStatusReadCensusTests</c>.
    /// On a method, constructor or property it covers that member. On a class with the default
    /// <see cref="Target"/> it covers the class's own members (not the members of a type nested in it); with
    /// <see cref="CensusMarkTarget.TypeInitializer"/> or <see cref="CensusMarkTarget.Markup"/> it covers that body only.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Class,
        AllowMultiple = true, Inherited = false)]
    public sealed class ReadsAssessmentStatusAttribute : CensusSiteMarkAttribute
    {
        public ReadsAssessmentStatusAttribute(string why) => Why = why;

        /// <summary>Plain prose; it ships in the client DLL.</summary>
        public string Why { get; }
    }

    /// <summary>
    /// Allows a product member to read a patch-level lookup result (<c>BuildStatus</c>, <c>MissedUpdate</c>,
    /// <c>MissedFix</c>) itself instead of taking its words from <c>BuildCatalogueService.Describe</c>. Read by
    /// <c>SQLTriage.Tests.BuildStatusReadCensusTests</c>. Same coverage rules as <see cref="ReadsAssessmentStatusAttribute"/>:
    /// on a member it covers that member; on a class with the default <see cref="Target"/> it covers the class's own
    /// members; with <see cref="CensusMarkTarget.TypeInitializer"/> or <see cref="CensusMarkTarget.Markup"/> that body only.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Class,
        AllowMultiple = true, Inherited = false)]
    public sealed class ReadsBuildStatusAttribute : CensusSiteMarkAttribute
    {
        public ReadsBuildStatusAttribute(string why) => Why = why;

        /// <summary>Plain prose; it ships in the client DLL.</summary>
        public string Why { get; }
    }
}
