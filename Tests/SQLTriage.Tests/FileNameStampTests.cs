/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Globalization;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public class FileNameStampTests
{
    private static readonly DateTime SampleUtc = new(2026, 10, 21, 3, 4, 5, DateTimeKind.Utc);

    [Fact]
    public void Utc_DefaultSiteFormat_AppendsTrailingZ()
    {
        var actual = FileNameStamp.Utc(new DateTime(2026, 10, 21, 3, 4, 5, DateTimeKind.Utc), "yyyyMMdd_HHmmss");
        Assert.Equal("20261021_030405Z", actual);
    }

    [Theory]
    [InlineData("yyyy-MM-dd-HHmm", "2026-10-21-0304Z")]
    [InlineData("yyyyMMdd-HHmm", "20261021-0304Z")]
    [InlineData("yyyyMMddHHmm", "202610210304Z")]
    [InlineData("yyyyMMdd_HHmm", "20261021_0304Z")]
    [InlineData("yyyyMMdd_HHmmss", "20261021_030405Z")]
    public void Utc_EachInScopeSiteFormat_AppendsTrailingZ(string format, string expected)
    {
        var actual = FileNameStamp.Utc(SampleUtc, format);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Utc_UnderNonEnglishCurrentCulture_UsesInvariantCulture()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var actual = FileNameStamp.Utc(SampleUtc, "yyyy-MM-dd-HHmm");
            Assert.Equal("2026-10-21-0304Z", actual);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }
}
