/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace SQLTriage.Data
{
    /// <summary>One process node of an <c>xml_deadlock_report</c>.</summary>
    /// <param name="Database">What the Deadlocks tab has always printed: <c>@currentdb</c>, else <c>@databasename</c>.
    /// On SQL Server 2017 <c>@currentdb</c> is a database ID (PROVED 2026-10-14: <c>currentdb="10"</c>, no
    /// <c>currentdbname</c>), so this is NOT a name. Kept byte-for-byte for the viewer's markup; anything that wants
    /// a name reads <see cref="DatabaseName"/>.</param>
    /// <param name="DatabaseId">The raw <c>@currentdb</c> (a database ID), or empty.</param>
    /// <param name="DatabaseName">A real name: <c>@currentdbname</c> (SQL 2019+), else <c>@databasename</c>, else
    /// null. Never the ID.</param>
    public sealed record DeadlockReportProcess(string Spid, string Database, string LoginName, string HostName,
        string WaitResource, string LockMode, string ProcName, string SqlText, bool IsVictim,
        string Priority, string TranCount, string ClientApp, string DatabaseId, string? DatabaseName)
    {
        /// <summary>Every <c>executionStack/frame</c> of the process, in document order (lane query-centric-drilldown,
        /// QC-3). Frame TEXT is "unknown" in a system_health report, so a text match reads <see cref="SqlText"/>
        /// (the input buffer), never a frame. Additive: the positional shape above is unchanged.</summary>
        public IReadOnlyList<DeadlockReportFrame> Frames { get; init; } = Array.Empty<DeadlockReportFrame>();
    }

    /// <summary>One <c>executionStack/frame</c>: the module, and the statement it was running as a sql_handle plus byte
    /// offsets. <see cref="StmtStart"/> is 0 and <see cref="StmtEnd"/> is -1 when the attribute is absent (the same
    /// convention sys.dm_exec_query_stats uses for "from the start" and "to the end"). PROVED present on SQL 2017 and
    /// 2022 reports by the lane's critic (QC-3).</summary>
    public sealed record DeadlockReportFrame(string ProcName, string SqlHandle, int StmtStart, int StmtEnd);

    /// <summary>One resource node (keylock, pagelock, objectlock, ...).</summary>
    /// <param name="ObjectName">What the Deadlocks tab has always printed: <c>@objectname</c>, else <c>@dbid</c>, else
    /// the element name. Kept for the viewer's markup.</param>
    /// <param name="QualifiedObjectName">The raw <c>@objectname</c> (<c>db.schema.object</c>) or null: never an ID and
    /// never an element name.</param>
    /// <param name="DatabaseId">The raw <c>@dbid</c>, or empty.</param>
    public sealed record DeadlockReportResource(string ObjectName, string LockType, string OwnerSpid, string OwnerMode,
        string WaiterSpid, string WaiterMode, string? QualifiedObjectName, string DatabaseId);

    /// <summary>A parsed deadlock: its processes, its resources and the (first) victim, or null when none is marked.</summary>
    public sealed record DeadlockReport(List<DeadlockReportProcess> Processes, List<DeadlockReportResource> Resources,
        DeadlockReportProcess? Victim);

    /// <summary>
    /// THE ONE PARSER of an <c>xml_deadlock_report</c> (lane findings-name-the-object, 2026-10-14). Extracted from
    /// <c>Components/Shared/DeadlockViewer.razor</c>, where it was a private method returning private records, so
    /// the alert engine could not reach it. The Deadlocks tab and the deadlock alert's subject resolver
    /// (<see cref="Services.AlertSubjectResolver"/>) both call <see cref="Parse"/>; a second parser is the defect this
    /// class exists to prevent. Guard: DeadlockReportParserTests (a real report captured on SQL 2022, and the SQL 2017
    /// shape whose <c>currentdb</c> is an ID).
    ///
    /// <para>Never throws: an empty, malformed or foreign document yields an empty report with no victim.</para>
    /// </summary>
    public static class DeadlockReportParser
    {
        public static DeadlockReport Parse(string? xml)
        {
            var processes = new List<DeadlockReportProcess>();
            var resources = new List<DeadlockReportResource>();

            if (string.IsNullOrWhiteSpace(xml))
                return new DeadlockReport(processes, resources, null);

            try
            {
                var doc = XDocument.Parse(xml);
                var deadlockNode = doc.Descendants("deadlock").FirstOrDefault()
                    ?? doc.Descendants("deadlock-list").Descendants("deadlock").FirstOrDefault();

                if (deadlockNode == null)
                    return new DeadlockReport(processes, resources, null);

                var victimId = deadlockNode.Element("victim-list")?.Element("victimProcess")?.Attribute("id")?.Value ?? "";

                // owner/waiter elements reference processes by @id (e.g. id="process1a2b"), not @spid —
                // build an id→spid map so resources can be joined back to their process nodes.
                var spidById = new Dictionary<string, string>();

                var processList = deadlockNode.Element("process-list")?.Elements("process") ?? Enumerable.Empty<XElement>();
                foreach (var proc in processList)
                {
                    var id = proc.Attribute("id")?.Value ?? "";
                    var procSpid = proc.Attribute("spid")?.Value ?? "";
                    if (id.Length > 0 && procSpid.Length > 0 && !spidById.ContainsKey(id))
                        spidById[id] = procSpid;
                    var inputBuf = proc.Element("inputbuf")?.Value?.Trim() ?? "";
                    var execStack = proc.Element("executionStack")?.Elements("frame").FirstOrDefault();
                    var frames = (proc.Element("executionStack")?.Elements("frame") ?? Enumerable.Empty<XElement>())
                        .Select(f => new DeadlockReportFrame(
                            f.Attribute("procname")?.Value ?? "",
                            f.Attribute("sqlhandle")?.Value ?? "",
                            int.TryParse(f.Attribute("stmtstart")?.Value, out var ss) ? ss : 0,
                            int.TryParse(f.Attribute("stmtend")?.Value, out var se) ? se : -1))
                        .ToList();
                    var procName = execStack?.Attribute("procname")?.Value ?? "";
                    var dbName = proc.Attribute("currentdbname")?.Value ?? proc.Attribute("databasename")?.Value;

                    processes.Add(new DeadlockReportProcess(
                        Spid: proc.Attribute("spid")?.Value ?? proc.Attribute("id")?.Value ?? "?",
                        Database: proc.Attribute("currentdb")?.Value ?? proc.Attribute("databasename")?.Value ?? "",
                        LoginName: proc.Attribute("loginname")?.Value ?? "",
                        HostName: proc.Attribute("hostname")?.Value ?? "",
                        WaitResource: proc.Attribute("waitresource")?.Value ?? "",
                        LockMode: proc.Attribute("lockMode")?.Value ?? "",
                        ProcName: procName,
                        SqlText: !string.IsNullOrEmpty(inputBuf) ? inputBuf : (execStack?.Value?.Trim() ?? ""),
                        IsVictim: id == victimId,
                        Priority: proc.Attribute("priority")?.Value ?? "",
                        TranCount: proc.Attribute("trancount")?.Value ?? "",
                        ClientApp: proc.Attribute("clientapp")?.Value ?? "",
                        DatabaseId: proc.Attribute("currentdb")?.Value ?? "",
                        DatabaseName: string.IsNullOrWhiteSpace(dbName) ? null : dbName
                    ) { Frames = frames });
                }

                // Resolve an owner/waiter element to a SPID: rare legacy formats carry @spid directly;
                // the standard xml_deadlock_report only carries @id, resolved via the map above.
                string ResolveSpid(XElement? el)
                {
                    if (el == null) return "";
                    var direct = el.Attribute("spid")?.Value;
                    if (!string.IsNullOrEmpty(direct)) return direct;
                    var refId = el.Attribute("id")?.Value ?? "";
                    return spidById.TryGetValue(refId, out var s) ? s : "";
                }

                var resourceList = deadlockNode.Element("resource-list")?.Elements() ?? Enumerable.Empty<XElement>();
                foreach (var res in resourceList)
                {
                    var ownerList = res.Elements("owner-list").Elements("owner").ToList();
                    var waiterList = res.Elements("waiter-list").Elements("waiter").ToList();

                    var rawObjectName = res.Attribute("objectname")?.Value;
                    var objectName = rawObjectName
                        ?? res.Attribute("dbid")?.Value ?? res.Name.LocalName;

                    resources.Add(new DeadlockReportResource(
                        ObjectName: objectName,
                        LockType: res.Name.LocalName,
                        OwnerSpid: ResolveSpid(ownerList.FirstOrDefault()),
                        OwnerMode: ownerList.FirstOrDefault()?.Attribute("mode")?.Value ?? "",
                        WaiterSpid: ResolveSpid(waiterList.FirstOrDefault()),
                        WaiterMode: waiterList.FirstOrDefault()?.Attribute("requestType")?.Value
                            ?? waiterList.FirstOrDefault()?.Attribute("mode")?.Value ?? "",
                        QualifiedObjectName: string.IsNullOrWhiteSpace(rawObjectName) ? null : rawObjectName,
                        DatabaseId: res.Attribute("dbid")?.Value ?? ""
                    ));
                }

                return new DeadlockReport(processes, resources, processes.FirstOrDefault(p => p.IsVictim));
            }
            catch
            {
                return new DeadlockReport(processes, resources, null);
            }
        }
    }
}
