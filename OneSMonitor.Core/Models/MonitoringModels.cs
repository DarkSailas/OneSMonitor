namespace OneSMonitor.Core.Models;

public class ClusterInfo
{
    public string Server { get; set; } = string.Empty;
    public int RasPort { get; set; } = 9001;
    public string ClusterUser { get; set; } = string.Empty;
    public string ClusterPassword { get; set; } = string.Empty;
    public string Environment { get; set; } = "PROD";
    public List<string> Databases { get; set; } = new();

    /// <summary>
    /// Адрес RAS: хост без порта кластера + порт RAS. Server может содержать "host:1540".
    /// </summary>
    public string RasAddress => $"{Server.Split(':')[0]}:{RasPort}";
    
    /// <summary>
    /// Имя хоста (без порта).
    /// </summary>
    public string HostName => Server.Split(':')[0];
}

public class InfoBaseStatus
{
    public string Name { get; set; } = string.Empty;
    public string InfoBaseId { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string Cluster { get; set; } = string.Empty;
    public int Status { get; set; }
    public string Message { get; set; } = string.Empty;
    public int SessionCount { get; set; }
    public int ConnectionCount { get; set; }
    public int BlockingSessions { get; set; }
    public string Environment { get; set; } = "PROD";
    public string SessionsDeny { get; set; } = "off";
    public string ScheduledJobsDeny { get; set; } = "off";
    
    // Поля СУБД (из вывода RAC)
    public string DbmsType { get; set; } = string.Empty;
    public string DbServer { get; set; } = string.Empty;
    public string DbName { get; set; } = string.Empty;
    
    // Статус доступности БД (проверяется отдельно через TCP-порт)
    public bool IsAccessible { get; set; } = true;
    public string? LastAccessError { get; set; }
    
    // Поля для анализа качества сессий и регламентных заданий
    public int HeavySessionsCount { get; set; }
    public int IdleSessionsCount { get; set; }
    public int FailedJobsCount { get; set; }
    public List<ScheduledJobInfo> RecentJobs { get; set; } = new();
}

public class ServiceStatus
{
    public string Server { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string State { get; set; } = "Unknown";
    public int Status { get; set; }
    public int? Pid { get; set; }
    public string Environment { get; set; } = "PROD";
    public bool Restarted { get; set; }
    public string? PathName { get; set; }
}

/// <summary>
/// Рабочий процесс кластера 1С (rphost)
/// </summary>
public class WorkerProcessInfo
{
    public string Host { get; set; } = string.Empty;
    public string Pid { get; set; } = string.Empty;
    public int Connections { get; set; }
    public long MemorySize { get; set; }
    public long MemoryCurrent { get; set; }
    public int Capacity { get; set; }
    public bool IsEnable { get; set; } = true;
    public string Running { get; set; } = "yes";
    public string StartedAt { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string ClusterName { get; set; } = string.Empty;
    public string InternalId { get; set; } = string.Empty;
    public int FailCount { get; set; } = 0;
    public string Environment { get; set; } = "PROD";
}

/// <summary>
/// Детальная информация о сессии 1С
/// </summary>
public class SessionDetail
{
    public string SessionId { get; set; } = string.Empty;
    public string InfoBaseName { get; set; } = string.Empty;
    public string InfoBaseId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string AppId { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string StartedAt { get; set; } = string.Empty;
    public string LastActiveAt { get; set; } = string.Empty;
    public long DurationCurrent { get; set; }
    public long DbmsBytesAll { get; set; }
    public long MemoryCurrent { get; set; }
    public string Server { get; set; } = string.Empty;
    public string Cluster { get; set; } = string.Empty;
    public string Environment { get; set; } = "PROD";
    public string ConnectionId { get; set; } = string.Empty;
    public string ConnectionPid { get; set; } = string.Empty;
}

/// <summary>
/// Информация о блокировке объекта метаданных
/// </summary>
public class LockInfo
{
    public string InfoBaseName { get; set; } = string.Empty;
    public string InfoBaseId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string ObjectType { get; set; } = string.Empty;
    public string LockedAt { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string Environment { get; set; } = "PROD";
}

public class LogEntry
{
    public DateTime Timestamp { get; set; }
    public string Level { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Exception { get; set; }
}

public class ServerMetrics
{
    public string Server { get; set; } = string.Empty;
    public float CpuLoad { get; set; }
    public int CpuCores { get; set; }
    public int CpuThreads { get; set; }
    public int CpuMaxClockSpeed { get; set; } // Максимальная частота CPU (МГц)
    public long FreeRamMb { get; set; }
    public long TotalRamMb { get; set; }
    public long UptimeSeconds { get; set; }    // Время работы ОС (из Win32_OperatingSystem.LastBootUpTime)
    public List<DiskInfo> Disks { get; set; } = new();
    public HashSet<string> ActiveAlerts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CriticalAlerts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

public class DiskInfo
{
    public string Name { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public long FreeGb { get; set; }
    public long SizeGb { get; set; }
}

public class ScheduledJobInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty; // "active" — активное, "completed" — выполнено, "failed" — ошибка
    public string StartedAt { get; set; } = string.Empty;
    public string FinishedAt { get; set; } = string.Empty;
}

public class ZabbixPacketInfo
{
    public DateTime Timestamp { get; set; }
    public int Count { get; set; }
    public double Duration { get; set; }
    public double SendDuration { get; set; }
    public long SizeBytes { get; set; }
    public string Status { get; set; } = "OK";
}

public class ZabbixBroadcastPayload
{
    public string LastTime { get; set; } = string.Empty;
    public double Duration { get; set; }
    public long LastSizeBytes { get; set; }
    public List<ZabbixPacketInfo> History { get; set; } = new();
}

public class RasServiceInfo
{
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; }
    public string ClusterName { get; set; } = string.Empty;
    public string State { get; set; } = "Unknown";
    public int Status { get; set; } // 1 — работает, 0 — ошибка
    public string? Message { get; set; }
    public int? Pid { get; set; }
    public string Environment { get; set; } = "PROD";
}
public class AppServiceInfo : ServiceStatus { }

public class DumpEventInfo
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }
}
