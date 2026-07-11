using OneSMonitor.Core.Models;
using System.Runtime.CompilerServices;

namespace OneSMonitor.Core.Services;

public static class RacParser
{
    // ===== Парсинг вывода RAC через Span<char> (без лишних аллокаций) =====
    private static List<Dictionary<string, string>> ParseBlocks(string output)
    {
        var result = new List<Dictionary<string, string>>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        var span = output.AsSpan();
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int start = 0;
        int length = span.Length;

        while (start < length)
        {
            int nextLineEnd = span[start..].IndexOf('\n');
            int lineLength = nextLineEnd == -1 ? length - start : nextLineEnd;
            var line = span.Slice(start, lineLength).Trim();

            if (line.IsEmpty)
            {
                if (current.Count > 0)
                {
                    result.Add(current);
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
            }
            else
            {
                int colonIdx = line.IndexOf(':');
                if (colonIdx > 0)
                {
                    var key = line[..colonIdx].Trim().ToString();
                    var val = line[(colonIdx + 1)..].Trim().ToString();
                    current[key] = val;
                }
            }

            if (nextLineEnd == -1) break;
            start += nextLineEnd + 1;
        }

        if (current.Count > 0) result.Add(current);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string Get(Dictionary<string, string> block, string key, string fallback = "")
        => block.TryGetValue(key, out var val) ? val : fallback;

    /// <summary>Парсит значение ключа из вывода RAC вида "key     : value". Пробелы обрезаются.</summary>
    public static string ParseKeyValue(string output, string key, string fallback = "off")
    {
        if (string.IsNullOrWhiteSpace(output)) return fallback;
        foreach (var rawLine in output.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            int colonIdx = line.IndexOf(':');
            if (colonIdx <= 0) continue;
            var lineKey = line[..colonIdx].Trim();
            if (lineKey.Equals(key, StringComparison.OrdinalIgnoreCase))
                return line[(colonIdx + 1)..].Trim().ToString();
        }
        return fallback;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetInt(Dictionary<string, string> block, string key, int fallback = 0)
        => block.TryGetValue(key, out var val) && int.TryParse(val, out var num) ? num : fallback;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetLong(Dictionary<string, string> block, string key, long fallback = 0)
        => block.TryGetValue(key, out var val) && long.TryParse(val, out var num) ? num : fallback;

    // ===== Парсинг списка кластеров → возвращает словарь [ID → Name] =====
    public static Dictionary<string, string> ParseClusters(string output)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in ParseBlocks(output))
        {
            var id = Get(block, "cluster");
            var name = Get(block, "name");
            if (!string.IsNullOrEmpty(id))
            {
                result[id] = !string.IsNullOrEmpty(name) ? name : id;
            }
        }
        return result;
    }

    // ===== Парсинг детального списка информационных баз =====
    public static List<InfoBaseStatus> ParseInfoBasesDetailed(string output, string server, string environment, string cluster = "")
    {
        var result = new List<InfoBaseStatus>();
        foreach (var block in ParseBlocks(output))
        {
            result.Add(new InfoBaseStatus
            {
                Name = Get(block, "name"),
                Server = server,
                Cluster = cluster,
                Environment = environment,
                SessionsDeny = Get(block, "sessions-deny", "off"),
                ScheduledJobsDeny = Get(block, "scheduled-jobs-deny", "off"),
                DbmsType = Get(block, "dbms"),
                DbServer = Get(block, "db-server"),
                DbName = Get(block, "db-name"),
                Status = 1
            });
        }
        return result;
    }

    public static List<(string Id, string Name)> ParseInfoBases(string output) // Упрощённый парсинг: ID + имя
    {
        var bases = new List<(string Id, string Name)>();
        foreach (var block in ParseBlocks(output))
        {
            var id = Get(block, "infobase");
            var name = Get(block, "name");
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
            {
                bases.Add((id, name));
            }
        }
        return bases;
    }

    public static Dictionary<string, int> ParseSessionCounts(string output) // Подсчёт сессий по информационным базам
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in ParseBlocks(output))
        {
            var ibId = Get(block, "infobase");
            if (!string.IsNullOrEmpty(ibId))
            {
                counts[ibId] = counts.GetValueOrDefault(ibId) + 1;
            }
        }
        return counts;
    }

    public static List<SessionDetail> ParseSessionDetails( // Детальный парсинг сессий
        string output, 
        Dictionary<string, string> ibIdToName,
        string server, string environment, string cluster = "",
        Dictionary<string, string>? connIdToPid = null)
    {
        var sessions = new List<SessionDetail>();
        foreach (var block in ParseBlocks(output))
        {
            var ibId = Get(block, "infobase");
            if (string.IsNullOrEmpty(ibId)) continue;

            var connId = Get(block, "connection");

            sessions.Add(new SessionDetail
            {
                SessionId = Get(block, "session"),
                InfoBaseId = ibId,
                InfoBaseName = ibIdToName.GetValueOrDefault(ibId, "—"),
                UserName = Get(block, "user-name"),
                AppId = Get(block, "app-id"),
                Host = Get(block, "host"),
                StartedAt = Get(block, "started-at"),
                LastActiveAt = Get(block, "last-active-at"),
                DurationCurrent = GetLong(block, "duration-current"),
                DbmsBytesAll = GetLong(block, "dbms-bytes-all"),
                MemoryCurrent = NormalizeMemory(GetLong(block, "memory-current")),
                Server = server,
                Cluster = cluster,
                Environment = environment,
                ConnectionId = connId ?? string.Empty,
                ConnectionPid = (connIdToPid != null && connId != null) ? connIdToPid.GetValueOrDefault(connId, "—") : "—"
            });
        }
        return sessions;
    }

    public static List<WorkerProcessInfo> ParseProcesses(string output, string server, string environment, string clusterName = "") // Парсинг рабочих процессов (rphost)
    {
        var processes = new List<WorkerProcessInfo>();
        foreach (var block in ParseBlocks(output))
        {
            var pid = Get(block, "pid");
            var internalId = Get(block, "process");
            if (string.IsNullOrEmpty(pid) && string.IsNullOrEmpty(internalId)) continue;

            processes.Add(new WorkerProcessInfo
            {
                Host = Get(block, "host"),
                Pid = pid,
                InternalId = internalId,
                ClusterName = clusterName,
                Connections = GetInt(block, "connections"),
                MemorySize = NormalizeMemory(GetLong(block, "memory-size")),
                MemoryCurrent = NormalizeMemory(GetLong(block, "memory-current")),
                Capacity = GetInt(block, "capacity"),
                IsEnable = Get(block, "is-enable") != "no",
                Running = Get(block, "running", "yes"),
                StartedAt = Get(block, "started-at"),
                FailCount = GetInt(block, "fail-count"),
                Server = server,
                Environment = environment
            });
        }
        return processes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] // Нормализация памяти: отрицательные значения → 0
    private static long NormalizeMemory(long val)
    {
        return val <= 0 ? 0 : val;
    }

    public static List<LockInfo> ParseLocks( // Парсинг блокировок объектов
        string output, 
        Dictionary<string, string> ibIdToName,
        string server, string environment)
    {
        var locks = new List<LockInfo>();
        foreach (var block in ParseBlocks(output))
        {
            var ibId = Get(block, "infobase");
            if (string.IsNullOrEmpty(ibId)) continue;

            locks.Add(new LockInfo
            {
                InfoBaseId = ibId,
                InfoBaseName = ibIdToName.GetValueOrDefault(ibId, ibId),
                SessionId = Get(block, "session"),
                ObjectType = Get(block, "object"),
                LockedAt = Get(block, "locked-at"),
                Server = server,
                Environment = environment
            });
        }
        return locks;
    }

    public static Dictionary<string, int> ParseConnectionCounts(string output) // Подсчёт подключений по информационным базам
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in ParseBlocks(output))
        {
            var ibId = Get(block, "infobase");
            if (!string.IsNullOrEmpty(ibId))
            {
                counts[ibId] = counts.GetValueOrDefault(ibId) + 1;
            }
        }
        return counts;
    }

    public static Dictionary<string, string> ParseConnectionPids(string output) // Сопоставление ID соединения -> PID процесса
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in ParseBlocks(output))
        {
            var connId = Get(block, "connection");
            var hostPid = Get(block, "host-pid");
            if (!string.IsNullOrEmpty(connId) && !string.IsNullOrEmpty(hostPid))
            {
                dict[connId] = hostPid;
            }
        }
        return dict;
    }

    public static List<ScheduledJobInfo> ParseScheduledJobs(string output) // Парсинг регламентных заданий
    {
        var jobs = new List<ScheduledJobInfo>();
        foreach (var block in ParseBlocks(output))
        {
            jobs.Add(new ScheduledJobInfo
            {
                Id = Get(block, "scheduled-job"),
                Name = Get(block, "name"),
                State = Get(block, "state"),
                StartedAt = Get(block, "started-at"),
                FinishedAt = Get(block, "finished-at")
            });
        }
        return jobs;
    }
}
