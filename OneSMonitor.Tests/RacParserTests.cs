using Xunit;
using OneSMonitor.Core.Services;

namespace OneSMonitor.Tests;

public class RacParserTests
{
    // ===== ParseKeyValue =====

    [Fact]
    public void ParseKeyValue_ReturnsValue_WhenKeyExists()
    {
        var output = "name     : MyCluster\nport     : 1541";
        var result = RacParser.ParseKeyValue(output, "name");
        Assert.Equal("MyCluster", result);
    }

    [Fact]
    public void ParseKeyValue_ReturnsFallback_WhenKeyMissing()
    {
        var output = "name : test";
        var result = RacParser.ParseKeyValue(output, "missing-key", "default");
        Assert.Equal("default", result);
    }

    [Fact]
    public void ParseKeyValue_ReturnsFallback_OnEmptyOutput()
    {
        var result = RacParser.ParseKeyValue("", "key", "off");
        Assert.Equal("off", result);
    }

    [Fact]
    public void ParseKeyValue_IsCaseInsensitive()
    {
        var output = "NAME : Value";
        var result = RacParser.ParseKeyValue(output, "name");
        Assert.Equal("Value", result);
    }

    [Fact]
    public void ParseKeyValue_TrimsWhitespace()
    {
        var output = "  key   :   value with spaces   ";
        var result = RacParser.ParseKeyValue(output, "key");
        Assert.Equal("value with spaces", result);
    }

    // ===== ParseClusters =====

    [Fact]
    public void ParseClusters_ReturnsEmptyDict_OnEmptyInput()
    {
        var result = RacParser.ParseClusters("");
        Assert.Empty(result);
    }

    [Fact]
    public void ParseClusters_ParsesSingleCluster()
    {
        var output = """
            cluster : cl1
            name    : Main Cluster
            """;
        var result = RacParser.ParseClusters(output);
        Assert.Single(result);
        Assert.Equal("Main Cluster", result["cl1"]);
    }

    [Fact]
    public void ParseClusters_ParsesMultipleClusters()
    {
        var output = """
            cluster : cl1
            name    : Cluster A

            cluster : cl2
            name    : Cluster B
            """;
        var result = RacParser.ParseClusters(output);
        Assert.Equal(2, result.Count);
        Assert.Equal("Cluster A", result["cl1"]);
        Assert.Equal("Cluster B", result["cl2"]);
    }

    [Fact]
    public void ParseClusters_UsesIdAsName_WhenNameMissing()
    {
        var output = """
            cluster : orphan-cluster
            port    : 1541
            """;
        var result = RacParser.ParseClusters(output);
        Assert.Equal("orphan-cluster", result["orphan-cluster"]);
    }

    // ===== ParseInfoBases =====

    [Fact]
    public void ParseInfoBases_ReturnsEmpty_OnEmptyInput()
    {
        var result = RacParser.ParseInfoBases("");
        Assert.Empty(result);
    }

    [Fact]
    public void ParseInfoBases_ParsesSingleInfobase()
    {
        var output = """
            infobase : ib1
            name     : Accounting
            """;
        var result = RacParser.ParseInfoBases(output);
        Assert.Single(result);
        Assert.Equal(("ib1", "Accounting"), result[0]);
    }

    [Fact]
    public void ParseInfoBases_SkipsEntry_WhenNameMissing()
    {
        var output = """
            infobase : ib1
            name     : HR

            infobase : ib2
            """;
        var result = RacParser.ParseInfoBases(output);
        Assert.Single(result);
        Assert.Equal("HR", result[0].Name);
    }

    // ===== ParseInfoBasesDetailed =====

    [Fact]
    public void ParseInfoBasesDetailed_ParsesAllFields()
    {
        var output = """
            name              : HRM
            infobase          : ib-hrm
            sessions-deny     : on
            scheduled-jobs-deny : off
            dbms              : MSSQL
            db-server         : sql01
            db-name           : HRM_DB
            """;
        var result = RacParser.ParseInfoBasesDetailed(output, "srv1", "PROD", "cl1");
        Assert.Single(result);
        var ib = result[0];
        Assert.Equal("HRM", ib.Name);
        Assert.Equal("srv1", ib.Server);
        Assert.Equal("cl1", ib.Cluster);
        Assert.Equal("PROD", ib.Environment);
        Assert.Equal("on", ib.SessionsDeny);
        Assert.Equal("off", ib.ScheduledJobsDeny);
        Assert.Equal("MSSQL", ib.DbmsType);
        Assert.Equal("sql01", ib.DbServer);
        Assert.Equal("HRM_DB", ib.DbName);
        Assert.Equal(1, ib.Status);
    }

    // ===== ParseSessionCounts =====

    [Fact]
    public void ParseSessionCounts_CountsCorrectly()
    {
        var output = """
            infobase : ib1
            session  : s1

            infobase : ib1
            session  : s2

            infobase : ib2
            session  : s3
            """;
        var result = RacParser.ParseSessionCounts(output);
        Assert.Equal(2, result["ib1"]);
        Assert.Equal(1, result["ib2"]);
    }

    [Fact]
    public void ParseSessionCounts_ReturnsEmpty_OnEmptyInput()
    {
        var result = RacParser.ParseSessionCounts("");
        Assert.Empty(result);
    }

    // ===== ParseSessionDetails =====

    [Fact]
    public void ParseSessionDetails_ParsesCorrectly()
    {
        var output = """
            infobase    : ib1
            session     : s1
            user-name   : Ivanov
            app-id      : 1CV8
            host        : WS-001
            duration-current : 3600
            dbms-bytes-all   : 1048576
            memory-current   : 262144
            started-at  : 2025-01-01T10:00:00
            last-active-at : 2025-01-01T11:00:00
            """;
        var ibMap = new Dictionary<string, string> { { "ib1", "Accounting" } };
        var result = RacParser.ParseSessionDetails(output, ibMap, "srv1", "PROD");
        Assert.Single(result);
        var s = result[0];
        Assert.Equal("s1", s.SessionId);
        Assert.Equal("ib1", s.InfoBaseId);
        Assert.Equal("Accounting", s.InfoBaseName);
        Assert.Equal("Ivanov", s.UserName);
        Assert.Equal("1CV8", s.AppId);
        Assert.Equal("WS-001", s.Host);
        Assert.Equal(3600, s.DurationCurrent);
        Assert.Equal(1048576, s.DbmsBytesAll);
        Assert.Equal(262144, s.MemoryCurrent);
        Assert.Equal("srv1", s.Server);
        Assert.Equal("PROD", s.Environment);
    }

    [Fact]
    public void ParseSessionDetails_SkipsEntry_WhenInfobaseMissing()
    {
        var output = """
            session : s1
            user-name : Ivanov
            """;
        var result = RacParser.ParseSessionDetails(output, new(), "srv1", "PROD");
        Assert.Empty(result);
    }

    [Fact]
    public void ParseSessionDetails_UsesDash_WhenIbNameNotFound()
    {
        var output = """
            infobase : unknown-ib
            session  : s1
            """;
        var result = RacParser.ParseSessionDetails(output, new(), "srv1", "PROD");
        Assert.Single(result);
        Assert.Equal("—", result[0].InfoBaseName);
    }

    // ===== ParseProcesses =====

    [Fact]
    public void ParseProcesses_ParsesCorrectly()
    {
        var output = """
            process     : proc1
            pid         : 12345
            host        : srv-app
            connections : 50
            memory-size : 1048576000
            memory-current : 524288000
            capacity    : 100
            is-enable   : yes
            running     : yes
            fail-count  : 2
            started-at  : 2025-01-01T00:00:00
            """;
        var result = RacParser.ParseProcesses(output, "srv1", "PROD", "ClusterA");
        Assert.Single(result);
        var p = result[0];
        Assert.Equal("12345", p.Pid);
        Assert.Equal("proc1", p.InternalId);
        Assert.Equal("srv-app", p.Host);
        Assert.Equal(50, p.Connections);
        Assert.Equal(1048576000, p.MemorySize);
        Assert.Equal(524288000, p.MemoryCurrent);
        Assert.Equal(100, p.Capacity);
        Assert.True(p.IsEnable);
        Assert.Equal("yes", p.Running);
        Assert.Equal(2, p.FailCount);
        Assert.Equal("srv1", p.Server);
        Assert.Equal("ClusterA", p.ClusterName);
        Assert.Equal("PROD", p.Environment);
    }

    [Fact]
    public void ParseProcesses_SkipsEntry_WhenPidAndProcessMissing()
    {
        var output = """
            host : srv-app
            connections : 10
            """;
        var result = RacParser.ParseProcesses(output, "srv1", "PROD");
        Assert.Empty(result);
    }

    // ===== ParseLocks =====

    [Fact]
    public void ParseLocks_ParsesCorrectly()
    {
        var output = """
            infobase  : ib1
            session   : s1
            object    : Справочник.Сотрудники
            locked-at : 2025-01-01T12:00:00
            """;
        var ibMap = new Dictionary<string, string> { { "ib1", "HRM" } };
        var result = RacParser.ParseLocks(output, ibMap, "srv1", "PROD");
        Assert.Single(result);
        var l = result[0];
        Assert.Equal("ib1", l.InfoBaseId);
        Assert.Equal("HRM", l.InfoBaseName);
        Assert.Equal("s1", l.SessionId);
        Assert.Equal("Справочник.Сотрудники", l.ObjectType);
        Assert.Equal("2025-01-01T12:00:00", l.LockedAt);
        Assert.Equal("srv1", l.Server);
        Assert.Equal("PROD", l.Environment);
    }

    [Fact]
    public void ParseLocks_SkipsEntry_WhenInfobaseMissing()
    {
        var output = """
            session : s1
            object  : Документ.Заказ
            """;
        var result = RacParser.ParseLocks(output, new(), "srv1", "PROD");
        Assert.Empty(result);
    }

    // ===== ParseConnectionCounts =====

    [Fact]
    public void ParseConnectionCounts_CountsCorrectly()
    {
        var output = """
            infobase : ib1

            infobase : ib1

            infobase : ib2
            """;
        var result = RacParser.ParseConnectionCounts(output);
        Assert.Equal(2, result["ib1"]);
        Assert.Equal(1, result["ib2"]);
    }

    [Fact]
    public void ParseConnectionCounts_ReturnsEmpty_OnEmptyInput()
    {
        var result = RacParser.ParseConnectionCounts("");
        Assert.Empty(result);
    }

    // ===== ParseScheduledJobs =====

    [Fact]
    public void ParseScheduledJobs_ParsesCorrectly()
    {
        var output = """
            scheduled-job : job1
            name          : Daily Backup
            state         : completed
            started-at    : 2025-01-01T02:00:00
            finished-at   : 2025-01-01T02:30:00
            """;
        var result = RacParser.ParseScheduledJobs(output);
        Assert.Single(result);
        var j = result[0];
        Assert.Equal("job1", j.Id);
        Assert.Equal("Daily Backup", j.Name);
        Assert.Equal("completed", j.State);
        Assert.Equal("2025-01-01T02:00:00", j.StartedAt);
        Assert.Equal("2025-01-01T02:30:00", j.FinishedAt);
    }

    [Fact]
    public void ParseScheduledJobs_ReturnsEmpty_OnEmptyInput()
    {
        var result = RacParser.ParseScheduledJobs("");
        Assert.Empty(result);
    }

    // ===== Edge cases =====

    [Fact]
    public void ParseBlocks_HandlesEmptyLines()
    {
        var output = """
            key1 : val1


            key2 : val2
            """;
        var clusters = RacParser.ParseClusters(output);
        // ParseClusters ищет блоки с "cluster", их нет — результат пустой
        Assert.Empty(clusters);
    }

    [Fact]
    public void ParseBlocks_HandlesTrailingNewline()
    {
        var output = "key : val\n";
        var result = RacParser.ParseKeyValue(output, "key");
        Assert.Equal("val", result);
    }

    [Fact]
    public void ParseBlocks_HandlesOnlyWhitespace()
    {
        var output = "   \n  \n  ";
        var result = RacParser.ParseClusters(output);
        Assert.Empty(result);
    }

    [Fact]
    public void ParseBlocks_HandlesColonInValue()
    {
        var output = "path : C:\\Program Files\\1Cv8\\bin";
        var result = RacParser.ParseKeyValue(output, "path");
        Assert.Equal(@"C:\Program Files\1Cv8\bin", result);
    }

    [Fact]
    public void ParseBlocks_HandlesEmptyValue()
    {
        var output = "key : ";
        var result = RacParser.ParseKeyValue(output, "key");
        Assert.Equal("", result);
    }

    [Fact]
    public void ParseBlocks_HandlesMultipleColons()
    {
        var output = "time : 10:30:45";
        var result = RacParser.ParseKeyValue(output, "time");
        Assert.Equal("10:30:45", result);
    }
}