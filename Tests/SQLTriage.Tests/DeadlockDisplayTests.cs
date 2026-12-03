/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

public sealed class DeadlockDisplayTests
{
    [Fact]
    public void DatabaseLabel_WhenDatabaseNameIsPresent_ReturnsDatabaseName()
    {
        var proc = new DeadlockReportProcess(
            Spid: "51",
            Database: "10",
            LoginName: "",
            HostName: "",
            WaitResource: "",
            LockMode: "",
            ProcName: "",
            SqlText: "",
            IsVictim: false,
            Priority: "0",
            TranCount: "1",
            ClientApp: "",
            DatabaseId: "10",
            DatabaseName: "AppDb");

        Assert.Equal("AppDb", DeadlockDisplay.DatabaseLabel(proc));
    }

    [Fact]
    public void DatabaseLabel_WhenDatabaseNameIsNullAndDatabaseIdIsPresent_ReturnsDatabaseIdLabel()
    {
        var proc = new DeadlockReportProcess(
            Spid: "51",
            Database: "10",
            LoginName: "",
            HostName: "",
            WaitResource: "",
            LockMode: "",
            ProcName: "",
            SqlText: "",
            IsVictim: false,
            Priority: "0",
            TranCount: "1",
            ClientApp: "",
            DatabaseId: "10",
            DatabaseName: null);

        Assert.Equal("database id 10", DeadlockDisplay.DatabaseLabel(proc));
    }

    [Fact]
    public void DatabaseLabel_WhenBothDatabaseNameAndDatabaseIdAreBlank_ReturnsDatabase()
    {
        var proc = new DeadlockReportProcess(
            Spid: "51",
            Database: "x",
            LoginName: "",
            HostName: "",
            WaitResource: "",
            LockMode: "",
            ProcName: "",
            SqlText: "",
            IsVictim: false,
            Priority: "0",
            TranCount: "1",
            ClientApp: "",
            DatabaseId: "",
            DatabaseName: null);

        Assert.Equal("x", DeadlockDisplay.DatabaseLabel(proc));
    }

    [Fact]
    public void ResourceLabel_WhenQualifiedObjectNameIsNotNull_ReturnsObjectName()
    {
        var res = new DeadlockReportResource(
            ObjectName: "db.dbo.T",
            LockType: "keylock",
            OwnerSpid: "51",
            OwnerMode: "X",
            WaiterSpid: "52",
            WaiterMode: "U",
            QualifiedObjectName: "db.dbo.T",
            DatabaseId: "10");

        Assert.Equal("db.dbo.T", DeadlockDisplay.ResourceLabel(res));
    }

    [Fact]
    public void ResourceLabel_WhenQualifiedObjectNameIsNullAndObjectNameMatchesDatabaseId_ReturnsDatabaseIdLabel()
    {
        var res = new DeadlockReportResource(
            ObjectName: "10",
            LockType: "keylock",
            OwnerSpid: "51",
            OwnerMode: "X",
            WaiterSpid: "52",
            WaiterMode: "U",
            QualifiedObjectName: null,
            DatabaseId: "10");

        Assert.Equal("database id 10", DeadlockDisplay.ResourceLabel(res));
    }

    [Fact]
    public void ResourceLabel_WhenQualifiedObjectNameIsNullAndDatabaseIdIsBlank_ReturnsObjectName()
    {
        var res = new DeadlockReportResource(
            ObjectName: "keylock",
            LockType: "keylock",
            OwnerSpid: "51",
            OwnerMode: "X",
            WaiterSpid: "52",
            WaiterMode: "U",
            QualifiedObjectName: null,
            DatabaseId: "");

        Assert.Equal("keylock", DeadlockDisplay.ResourceLabel(res));
    }

    [Fact]
    public void Sql2017FixtureRoundTrip_ReturnsDatabaseId10ForEveryProcess()
    {
        var report = DeadlockReportParser.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures",
            "deadlock-report-old2017-scrubbed-2026-10-14.xml")));

        Assert.NotEmpty(report.Processes);
        Assert.All(report.Processes, p => Assert.Equal("database id 10", DeadlockDisplay.DatabaseLabel(p)));
    }
}
