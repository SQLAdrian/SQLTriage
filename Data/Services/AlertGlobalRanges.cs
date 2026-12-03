/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// B0-1 (lane b0-1-alert-settings-fix, 2026-12-03): the allowed range of each number in the Alerts page's Global
    /// Settings grid. INVARIANT: the page's inputs take their HTML min and max from these constants, the page saves
    /// nothing outside them (an emptied box binds 0 and is refused too), and the engine skips a destructive action
    /// (retention purge, auto-acknowledge) for a cycle when the stored value is outside them. It never clamps one.
    /// Guards: A3FixAlertsTests (B0_1_* facts) and AlertGlobalRangeEngineTests.
    /// </summary>
    public static class AlertGlobalRanges
    {
        public const int ReminderMin = 1, ReminderMax = 1440;
        public const int AutoAcknowledgeMin = 1, AutoAcknowledgeMax = 168;
        public const int RetentionMin = 30, RetentionMax = 730;

        public static bool InRange(int value, int min, int max) => value >= min && value <= max;
    }
}
