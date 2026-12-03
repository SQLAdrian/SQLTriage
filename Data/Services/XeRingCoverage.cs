/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Xml;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE ONE PLACE that decides whether an Extended Events <c>ring_buffer</c> target can be fully seen (lane
    /// bundle-xe-ring-buffer-panels, invariant I-1). Its <c>RingBufferTarget</c> header says two different losses:
    /// <list type="bullet">
    /// <item><c>truncated="1"</c>: the XML view of <c>target_data</c> is capped at about 8 MiB and keeps the OLDEST retained
    /// events, so the NEWEST are not visible (PROVED 2026-10-26 on MSI\NEW2022 and MSI\OLD2017: system_health's ring read
    /// truncated="1" on both, builder/live/b01-fields-*.out).</item>
    /// <item><c>totalEventsProcessed &gt; eventCount</c>: the ring wrapped and overwrote its OLDEST events.</item>
    /// </list>
    /// Readers: <c>BlockingForensicsService</c> (its ring fallback) and the guarded capture's <c>XeRingRead.Lost</c>. Tests:
    /// <c>SQLTriage.Tests.XeRingCoverageTests</c>; the census of ring readers is
    /// <c>SQLTriage.Tests.AlertEventSourceRecordedCensusTests.Every_csharp_ring_buffer_reader_is_pinned_with_its_coverage_test</c>.
    /// </summary>
    public static class XeRingCoverage
    {
        /// <summary>The header of a ring buffer target. <see cref="Wrapped"/>: the ring overwrote its oldest events.</summary>
        public sealed record Header(bool Truncated, long EventCount, long TotalEventsProcessed)
        {
            public bool Wrapped => TotalEventsProcessed > EventCount;
            public bool Blind => Truncated || Wrapped;
        }

        /// <summary>The header from the three attribute values as SQL returns them (null = not read).</summary>
        public static Header? FromValues(int? truncated, long? eventCount, long? totalEventsProcessed) =>
            truncated is null && eventCount is null && totalEventsProcessed is null
                ? null
                : new Header(truncated == 1, eventCount ?? 0, totalEventsProcessed ?? 0);

        /// <summary>The header of a <c>RingBufferTarget</c> XML document (DTD prohibited; only the root's attributes are read).
        /// Null when the text is empty or its root is not a RingBufferTarget.</summary>
        public static Header? Parse(string? xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return null;
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };
            using var r = XmlReader.Create(new StringReader(xml), settings);
            while (r.Read())
            {
                if (r.NodeType != XmlNodeType.Element) continue;
                if (r.LocalName != "RingBufferTarget") return null;
                return new Header(r.GetAttribute("truncated") == "1", Long(r.GetAttribute("eventCount")), Long(r.GetAttribute("totalEventsProcessed")));
            }
            return null;
        }

        private static long Long(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

        /// <summary>The client sentence for a ring that cannot be fully seen, or null when it can (<see cref="CannotSeeText"/>
        /// family). A truncated view outranks a wrap: the newest events are the ones a reader is asked about.</summary>
        public static string? CannotSeeSentence(Header? h) =>
            h is null ? null
            : h.Truncated ? CannotSeeText.RingBufferFullNewestHidden
            : h.Wrapped ? CannotSeeText.RingBufferWrappedOldestLost
            : null;
    }
}
