/* In the name of God, the Merciful, the Compassionate */

#nullable enable

namespace SQLTriage.Data
{
    /// <summary>
    /// Display labels for <see cref="DeadlockReportProcess"/> and <see cref="DeadlockReportResource"/> in the Deadlocks
    /// tab (<c>Components/Shared/DeadlockViewer.razor</c>, lane sqltriage-deadlockviewer-database-id, INV-1).
    /// </summary>
    public static class DeadlockDisplay
    {
        public static string DatabaseLabel(DeadlockReportProcess p)
        {
            if (!string.IsNullOrWhiteSpace(p.DatabaseName))
                return p.DatabaseName!;
            if (!string.IsNullOrWhiteSpace(p.DatabaseId))
                return "database id " + p.DatabaseId;
            return p.Database;
        }

        public static string ResourceLabel(DeadlockReportResource r)
        {
            if (r.QualifiedObjectName is not null)
                return r.ObjectName;
            if (!string.IsNullOrWhiteSpace(r.DatabaseId) && r.ObjectName == r.DatabaseId)
                return "database id " + r.DatabaseId;
            return r.ObjectName;
        }
    }
}
