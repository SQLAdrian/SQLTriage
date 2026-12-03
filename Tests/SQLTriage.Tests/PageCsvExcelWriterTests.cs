/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Cli;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Behaviour of the Excel-opened CSV writers a test can call (K1, lane antigravity-waves-1-7-land): the QuickCheck
    /// page file and the Benchmark download guard every cell and write numbers with the invariant culture; the CLI's
    /// own file and the Vulnerability Assessment file, which programs read, keep their bytes. The set of writers is the
    /// census's job (<see cref="PageCsvCellCensusTests"/>); this class proves what a guarded writer puts in the file.
    /// <para><c>PageCsv.Number</c> is reached by reflection on purpose: the red-first step compiles these tests against
    /// the base, where the method does not exist yet, and a test that fails to compile proves nothing.</para>
    /// </summary>
    public sealed class PageCsvExcelWriterTests
    {
        private const string Formula = "=HYPERLINK(\"http://evil\",\"x\")";
        private const string FormulaCell = "\"'=HYPERLINK(\"\"http://evil\"\",\"\"x\"\")\"";

        private static string Number(IFormattable? value, string? format = null)
        {
            var method = typeof(PageCsv).GetMethod("Number", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.True(method != null, "PageCsv.Number(IFormattable, string) does not exist: numeric cells have no invariant path.");
            return (string)method!.Invoke(null, new object?[] { value, format })!;
        }

        /// <summary>Runs <paramref name="body"/> under a culture with a decimal comma, a dot group separator and a
        /// negative sign no other culture uses, so a culture-formatted number cannot pass by accident.</summary>
        private static void UnderAForeignCulture(Action body)
        {
            var before = CultureInfo.CurrentCulture;
            var foreign = (CultureInfo)CultureInfo.GetCultureInfo("de-DE").Clone();
            foreign.NumberFormat.NegativeSign = "~";
            try
            {
                CultureInfo.CurrentCulture = foreign;
                Assert.Equal("~0,5", (-0.5).ToString());   // the control: this culture really changes the text
                body();
            }
            finally { CultureInfo.CurrentCulture = before; }
        }

        // ── K1-R2: a number the code formats stays a number in every culture ──

        [Fact]
        public void Number_writes_the_invariant_text_under_a_decimal_comma_culture()
        {
            UnderAForeignCulture(() =>
            {
                Assert.Equal("-0.5", Number(-0.5));
                Assert.Equal("1234.50", Number(1234.5, "F2"));
                Assert.Equal("-7", Number(-7));
                Assert.Equal("9000000000", Number(9000000000L));
                Assert.Equal("0.25", Number(0.25m));
                Assert.Equal("1.5", Number(1.5f));
                Assert.Equal("", Number(null));
                Assert.Equal("3", Number((int?)3));
                // A grouped format puts a comma in the text: the cell is quoted so it cannot split the row.
                Assert.Equal("\"1,234,567\"", Number(1234567, "N0"));
                // The string exemption stays: the invariant text of a signed number passes Cell untouched.
                Assert.Equal("-0.5", PageCsv.Cell(Number(-0.5)));
            });
        }

        [Fact]
        public void Benchmark_download_writes_invariant_numbers_under_a_decimal_comma_culture()
        {
            UnderAForeignCulture(() =>
            {
                var row = new BenchmarkCsv.BenchmarkCsvRow("Latency", "ms", new Dictionary<string, double> { { "SRV", -0.5 } });
                var csv = BenchmarkCsv.Build(new[] { "SRV" }, new[] { row });
                Assert.Contains("\"Latency (ms)\",-0.50\r\n", csv);
            });
        }

        // ── K1-R1: the QuickCheck page file (Pages/QuickCheck.razor AutoExportQuickCheckResults) ──

        private static CheckResult SqlSourced() => new()
        {
            CheckId = "K1-1",
            CheckName = Formula,
            InstanceName = "+srv",
            Category = "@cat",
            Severity = "High",
            Message = "-- comment",
            AcceptanceReason = "\tdeferred",
            Description = "=1+1",
            Passed = false,
            ActualValue = -5,
            ExpectedValue = 1,
            DurationMs = 1234,
            ExecutedAt = new DateTime(2026, 12, 1, 1, 2, 3, DateTimeKind.Utc),
        };

        [Fact]
        public void QuickCheck_page_csv_neutralises_a_formula_in_every_text_cell()
        {
            var text = CsvResultWriter.BuildQuickCheckPageCsv(new[] { SqlSourced() }, null, null);

            Assert.Contains(FormulaCell, text);            // CheckName
            Assert.Contains("\"'+srv\"", text);            // Instance
            Assert.Contains("\"'@cat\"", text);            // Category
            Assert.Contains("\"'-- comment\"", text);      // Message
            Assert.Contains("\"'\tdeferred\"", text);      // AcceptanceReason
            Assert.DoesNotContain(",\"=", text);
            Assert.DoesNotContain(",=", text);

            // Every row still has the header's column count, and the projection tail guards its cells too.
            var csv = ExportFindingFieldsCensusTests.ParseCsv(text);
            Assert.All(csv, row => Assert.Equal(csv[0].Count, row.Count));
            Assert.All(csv[1], cell => Assert.False(cell.StartsWith("=", StringComparison.Ordinal), "an unguarded formula cell: " + cell));
        }

        [Fact]
        public void QuickCheck_page_csv_writes_invariant_numbers_under_a_foreign_culture()
        {
            UnderAForeignCulture(() =>
            {
                var csv = ExportFindingFieldsCensusTests.ParseCsv(
                    CsvResultWriter.BuildQuickCheckPageCsv(new[] { SqlSourced() }, null, null));
                var header = csv[0];
                Assert.Equal("-5", csv[1][header.IndexOf("ActualValue")]);
                Assert.Equal("1", csv[1][header.IndexOf("ExpectedValue")]);
                Assert.Equal("1234", csv[1][header.IndexOf("DurationMs")]);
                Assert.Equal("False", csv[1][header.IndexOf("Passed")]);
                Assert.Equal("2026-12-01T01:02:03.0000000Z", csv[1][header.IndexOf("ExecutedAt")]);
            });
        }

        [Fact]
        public void QuickCheck_page_csv_keeps_its_bytes_for_cells_that_need_no_guard()
        {
            var r = new CheckResult
            {
                CheckId = "K1-2", CheckName = "Auto shrink", InstanceName = "SRV-A", Category = "Configuration", Severity = "High",
                Message = "2 databases, 3 unread", Passed = true, ActualValue = 4, ExpectedValue = 4, DurationMs = 12,
                ExecutedAt = new DateTime(2026, 12, 1, 1, 2, 3, DateTimeKind.Utc),
            };
            var line = CsvResultWriter.BuildQuickCheckPageCsv(new[] { r }, null, null)
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)[1];
            Assert.StartsWith(
                "\"SRV-A\",\"K1-2\",\"Auto shrink\",\"Configuration\",\"High\",True,False,\"\",4,4,\"2 databases, 3 unread\",12,\"2026-12-01T01:02:03.0000000Z\",",
                line);
        }

        // ── The CLI's own file is read by scripts: its bytes are unchanged (Adrian 2026-12-01 09:11) ──

        [Fact]
        public void Cli_csv_is_machine_read_and_keeps_its_bytes()
        {
            var dir = Path.Combine(Path.GetTempPath(), "k1-cli-" + Guid.NewGuid().ToString("N"));
            try
            {
                var path = CsvResultWriter.Write(new[] { SqlSourced() }, dir, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
                var text = File.ReadAllText(path);
                Assert.Contains("+srv,K1-1,\"=HYPERLINK(\"\"http://evil\"\",\"\"x\"\")\",@cat,High,", text);
                Assert.Contains(",-- comment,", text);
                Assert.DoesNotContain("'=", text);
                Assert.DoesNotContain("'+srv", text);
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        }

        // ── The Vulnerability Assessment file is MACHINE-READ (small gate K1-G02; Adrian 2026-12-01 12:23, meta
        //    auto-upload and the SQLDBA chain read it, so its bytes are dev main's (80f96f6c): no formula guard. ──

        [Fact]
        public void Vulnerability_assessment_csv_is_machine_read_and_keeps_dev_mains_bytes()
        {
            var service = new SqlAssessmentService(
                NullLogger<SqlAssessmentService>.Instance,
                connectionManager: null!,
                bundle: new FakeBundleAccessor().SetLocked());
            var summary = new AssessmentSummary
            {
                Results =
                {
                    new AssessmentResult
                    {
                        CheckId = "CHK-1", DisplayId = "CHK-1", DisplayName = Formula, Message = "-- comment",
                        Severity = "+sev", RawSeverity = "-raw", TargetName = "@target", TargetType = "Server",
                        Category = "Security", Description = "d", Remediation = "r", HelpLink = "https://example.com",
                        Status = "@status",
                    },
                },
            };

            var line = service.ExportToCsv(summary).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)[1];

            // Every cell as dev main wrote it: quoted, quotes doubled where the cell went through EscapeCsv, and no
            // leading quote mark anywhere. Red at 1e948d59: the line carried '=HYPERLINK, '-- comment, '+sev, '-raw, '@target, '@status.
            Assert.StartsWith(
                "\"CHK-1\",\"=HYPERLINK(\"\"http://evil\"\",\"\"x\"\")\",\"-- comment\",\"+sev\",\"-raw\",\"@target\",\"Server\","
                + "\"Security\",\"d\",\"r\",\"https://example.com\",\"@status\"",
                line);
            Assert.DoesNotContain("\"'", line);
            Assert.EndsWith(",\"\",\"\",\"\",\"\",\"\"", line);
        }

        // ── K1-R5 (small gate K1-G03): an OBJECT cell goes through PageCsv.Value, by its runtime type ──

        private static string Value(object? value, bool alwaysQuote = false)
        {
            var method = typeof(PageCsv).GetMethod("Value", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.True(method != null, "PageCsv.Value(object, bool) does not exist: an object cell holding a number has no invariant path.");
            return (string)method!.Invoke(null, new object?[] { value, alwaysQuote })!;
        }

        [Fact]
        public void Value_writes_a_boxed_number_with_the_invariant_culture_and_everything_else_as_Cell_did()
        {
            UnderAForeignCulture(() =>
            {
                // The control: this is what the two writers wrote for a boxed -0.5 before: the culture's own text
                // (under de-DE proper it is '-0,5, text with a quote mark; this test culture's minus sign is ~).
                Assert.Equal("\"~0,5\"", PageCsv.Cell(((object)(-0.5)).ToString(), alwaysQuote: true));

                Assert.Equal("\"-0.5\"", Value(-0.5, alwaysQuote: true));
                Assert.Equal("\"-0.5\"", Value(-0.5m, alwaysQuote: true));
                Assert.Equal("\"-0.5\"", Value(-0.5f, alwaysQuote: true));
                Assert.Equal("-0.5", Value(-0.5));
                Assert.Equal("\"-5\"", Value(-5, alwaysQuote: true));
                Assert.Equal("\"9000000000\"", Value(9000000000L, alwaysQuote: true));
                Assert.Equal("\"\"", Value(null, alwaysQuote: true));
                Assert.Equal("\"\"", Value(DBNull.Value, alwaysQuote: true));
                Assert.Equal("", Value(DBNull.Value));
                Assert.Equal("\"\"", Value(double.NaN, alwaysQuote: true));

                // Text is still guarded, and the other types are written exactly as Cell(v.ToString()) wrote them.
                Assert.Equal("\"'=1+1\"", Value("=1+1", alwaysQuote: true));
                Assert.Equal("\"'-0,5\"", Value("-0,5", alwaysQuote: true));
                var when = new DateTime(2026, 12, 1, 1, 2, 3);
                Assert.Equal(PageCsv.Cell(when.ToString(), alwaysQuote: true), Value(when, alwaysQuote: true));
                Assert.Equal(PageCsv.Cell(true.ToString(), alwaysQuote: true), Value(true, alwaysQuote: true));
                var id = Guid.NewGuid();
                Assert.Equal(PageCsv.Cell(id.ToString(), alwaysQuote: true), Value(id, alwaysQuote: true));
                Assert.Equal("\"System.Byte[]\"", Value(new byte[] { 1 }, alwaysQuote: true));
            });
        }

        // ── Small gate K1-G04, K1-G05: Number takes the eleven numeric types, and a non-finite value is an empty cell ──

        [Fact]
        public void Number_writes_an_empty_cell_for_a_value_that_is_not_finite()
        {
            Assert.Equal("", Number(double.NaN));
            Assert.Equal("", Number(double.PositiveInfinity));
            Assert.Equal("", Number(double.NegativeInfinity));
            Assert.Equal("", Number(float.NaN));
            Assert.Equal("", Number(float.NegativeInfinity));

            // BenchmarkCsv.Build is the writer that could hold one (a metric with no reading).
            var row = new BenchmarkCsv.BenchmarkCsvRow("Latency", "ms", new Dictionary<string, double> { { "A", double.NaN }, { "B", double.NegativeInfinity } });
            Assert.Contains("\"Latency (ms)\",,\r\n", BenchmarkCsv.Build(new[] { "A", "B" }, new[] { row }));
        }

        [Fact]
        public void Number_refuses_a_value_that_is_not_one_of_the_eleven_numeric_types()
        {
            foreach (var notANumber in new IFormattable[]
                     {
                         TimeSpan.FromSeconds(-5), new DateTime(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                         Guid.Empty, DayOfWeek.Monday,
                     })
            {
                var thrown = Assert.Throws<TargetInvocationException>(() => Number(notANumber));
                var refused = Assert.IsType<ArgumentException>(thrown.InnerException);

                // A1-G07: the words are the same for every type (a constant), and the type refused is in Data.
                Assert.StartsWith("PageCsv.Number takes a numeric value only", refused.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(notANumber.GetType().Name, refused.Message, StringComparison.Ordinal);
                Assert.Equal(notANumber.GetType().Name, refused.Data["PageCsv.RefusedValueType"] as string);
            }

            foreach (var number in new IFormattable[] { (sbyte)-1, (byte)1, (short)-1, (ushort)1, -1, 1u, -1L, 1ul, -1.5m, -1.5f, -1.5 })
                Assert.False(string.IsNullOrEmpty(Number(number)), number.GetType().Name + " is a numeric type and must be written");
        }
    }
}
