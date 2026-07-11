using System.Management;
using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

/// <summary>Интерфейс сервиса мониторинга Work Resources (RemoteApp/терминальные серверы).</summary>
public interface IWorkResourcesService
{
    /// <summary>Получить текущее состояние всех RemoteApp серверов.</summary>
    List<WorkResourceMachineInfo> GetCurrentState();

    /// <summary>Принудительно запустить сбор данных (не ожидая интервала).</summary>
    Task CollectAsync(CancellationToken ct);

    /// <summary>Завершить процесс по PID на указанном сервере.</summary>
    Task<(bool Success, string Message)> TerminateProcessAsync(string server, int pid, CancellationToken ct);

    /// <summary>Завершить все процессы пользователя на указанном сервере (завершение сеанса).</summary>
    Task<(bool Success, string Message, int TerminatedCount)> TerminateUserSessionAsync(string server, string userName, CancellationToken ct);
}

/// <summary>Сервис сбора данных о RemoteApp/терминальных серверах через WMI.</summary>
public class WorkResourcesService : IWorkResourcesService
{
    private readonly ILogger<WorkResourcesService> _logger;
    private readonly OneSMonitorConfig _cfg;
    private readonly IResourceAlertService _alertService;
    private readonly IConfiguration _configuration;

    private List<WorkResourceMachineInfo> _currentState = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    // Семафор для ограничения параллельных WMI-подключений (не более 8 одновременно)
    private readonly SemaphoreSlim _wmiSemaphore = new(8, 8);

    // Словарь для отслеживания времени последней проверки RDP-порта
    private readonly ConcurrentDictionary<string, DateTime> _lastRdpCheck = new(StringComparer.OrdinalIgnoreCase);

    public WorkResourcesService(
        ILogger<WorkResourcesService> logger,
        IOptions<OneSMonitorConfig> config,
        IResourceAlertService alertService,
        IConfiguration configuration)
    {
        _logger = logger;
        _cfg = config.Value;
        _alertService = alertService;
        _configuration = configuration;
    }

    public List<WorkResourceMachineInfo> GetCurrentState()
    {
        return _currentState;
    }

    public async Task CollectAsync(CancellationToken ct)
    {
        var servers = _cfg.WorkResources?.Servers ?? new List<string>();
        if (servers.Count == 0) return;

        var results = new ConcurrentBag<WorkResourceMachineInfo>();

        await Task.WhenAll(servers.Select(async host =>
        {
            await _wmiSemaphore.WaitAsync(ct);
            try
            {
                var info = await CollectServerAsync(host, ct);
                results.Add(info);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("WorkResources: ошибка сбора {host}: {msg}", host, ex.Message);
                results.Add(new WorkResourceMachineInfo
                {
                    Server = host,
                    IsOnline = false,
                    RdpStatus = "Error",
                    UpdatedAt = DateTime.Now
                });
            }
            finally
            {
                _wmiSemaphore.Release();
            }
        }));

        var list = results.OrderBy(r => r.Server).ToList();

        await _lock.WaitAsync(ct);
        try
        {
            _currentState = list;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Success, string Message)> TerminateProcessAsync(string server, int pid, CancellationToken ct)
    {
        try
        {
            var scope = CreateScope(server);
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

            var query = new ObjectQuery($"SELECT * FROM Win32_Process WHERE ProcessId = {pid}");
            using var searcher = new ManagementObjectSearcher(scope, query);
            var proc = searcher.Get().Cast<ManagementObject>().FirstOrDefault();

            if (proc == null)
                return (false, $"Процесс PID={pid} не найден на {server}");

            var result = proc.InvokeMethod("Terminate", null);
            var code = result != null ? (uint)result : 99u;

            return code == 0
                ? (true, $"Процесс PID={pid} успешно завершён на {server}")
                : (false, $"Ошибка завершения процесса PID={pid} на {server}: код {code}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WorkResources: ошибка завершения процесса PID={pid} на {server}", pid, server);
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string Message, int TerminatedCount)> TerminateUserSessionAsync(string server, string userName, CancellationToken ct)
    {
        try
        {
            var scope = CreateScope(server);
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Ищем все процессы 1cv8/1cv8c, принадлежащие данному пользователю
            var query = new ObjectQuery("SELECT ProcessId, Name FROM Win32_Process WHERE Name LIKE '1cv8%' OR Name LIKE '1cv8c%'");
            using var searcher = new ManagementObjectSearcher(scope, query);
            var procs = searcher.Get().Cast<ManagementObject>().ToList();

            var terminatedPids = new List<int>();
            foreach (var proc in procs)
            {
                var pid = Convert.ToInt32(proc["ProcessId"]);
                var args = new object[] { "", "" };
                var getOwnerResult = (uint)proc.InvokeMethod("GetOwner", args);
                if (getOwnerResult == 0 && args[0] is string owner && !string.IsNullOrEmpty(owner))
                {
                    // Сравниваем имя пользователя (без домена)
                    var procUser = owner;
                    var targetUser = userName.Contains('\\') ? userName.Split('\\')[1] : userName;
                    if (!string.Equals(procUser, targetUser, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else
                {
                    continue; // Не можем определить владельца — пропускаем
                }

                // Завершаем процесс
                var result = proc.InvokeMethod("Terminate", null);
                var code = result != null ? (uint)result : 99u;
                if (code == 0)
                {
                    terminatedPids.Add(pid);
                }
            }

            if (terminatedPids.Count == 0)
                return (false, $"Не найдено процессов 1С пользователя {userName} на {server}", 0);

            return (true, $"Завершено {terminatedPids.Count} процессов пользователя {userName} на {server} (PID: {string.Join(", ", terminatedPids)})", terminatedPids.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WorkResources: ошибка завершения сеанса пользователя {user} на {server}", userName, server);
            return (false, ex.Message, 0);
        }
    }

    private async Task<WorkResourceMachineInfo> CollectServerAsync(string host, CancellationToken ct)
    {
        var info = new WorkResourceMachineInfo
        {
            Server = host,
            IsOnline = false,
            RdpStatus = "Unknown",
            UpdatedAt = DateTime.Now
        };

        // 1. Проверка доступности (ping)
        var isPingOk = await PingHostAsync(host);
        if (!isPingOk)
        {
            info.RdpStatus = "Offline";
            return info;
        }

        info.IsOnline = true;

        // 2. Проверка RDP-порта (3389) — только если истёк интервал RdpCheckIntervalSeconds
        var rdpInterval = TimeSpan.FromSeconds(_cfg.WorkResources?.RdpCheckIntervalSeconds ?? 900);
        if (_lastRdpCheck.TryGetValue(host, out var lastCheck) && (DateTime.Now - lastCheck) < rdpInterval)
        {
            // Используем предыдущий статус RDP из кэша
            var prevState = _currentState.FirstOrDefault(m => m.Server.Equals(host, StringComparison.OrdinalIgnoreCase));
            info.RdpStatus = prevState?.RdpStatus ?? "Unknown";
        }
        else
        {
            info.RdpStatus = await CheckRdpPortWithRetriesAsync(host);
            _lastRdpCheck[host] = DateTime.Now;
        }

        // 3. WMI: метрики CPU/RAM/Disk
        try
        {
            var scope = CreateScope(host);
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Процессор (CPU)
            using var cpuSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT LoadPercentage FROM Win32_Processor"));
            var cpuLoads = cpuSearcher.Get().Cast<ManagementObject>().Select(o => Convert.ToInt32(o["LoadPercentage"])).ToList();
            info.CpuLoad = cpuLoads.Any() ? (int)cpuLoads.Average() : 0;

            // Оперативная память и время аптайма
            using var ramSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT FreePhysicalMemory, TotalVisibleMemorySize, LastBootUpTime FROM Win32_OperatingSystem"));
            var os = ramSearcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (os != null)
            {
                info.FreeRamMb = Convert.ToInt64(os["FreePhysicalMemory"]) / 1024;
                info.TotalRamMb = Convert.ToInt64(os["TotalVisibleMemorySize"]) / 1024;

                // Время аптайма
                if (os["LastBootUpTime"] is string bootStr && ManagementDateTimeConverter.ToDateTime(bootStr) is var bootTime)
                {
                    info.UptimeSeconds = (long)(DateTime.Now - bootTime).TotalSeconds;
                }
            }

            // Логические диски
            using var diskSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceID, VolumeName, FreeSpace, Size FROM Win32_LogicalDisk WHERE DriveType = 3"));
            foreach (ManagementObject disk in diskSearcher.Get())
            {
                info.Disks.Add(new DiskInfo
                {
                    Name = disk["DeviceID"]?.ToString() ?? "",
                    Label = disk["VolumeName"]?.ToString() ?? "",
                    FreeGb = Convert.ToInt64(disk["FreeSpace"]) / 1_073_741_824,
                    SizeGb = Convert.ToInt64(disk["Size"]) / 1_073_741_824
                });
            }

            // 4. Процессы 1cv8/1cv8c
            using var procSearcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT ProcessId, Name, CommandLine, WorkingSetSize FROM Win32_Process WHERE Name LIKE '1cv8%' OR Name LIKE '1cv8c%'"));
            foreach (ManagementObject proc in procSearcher.Get())
            {
                var pid = Convert.ToInt32(proc["ProcessId"]);
                var procName = proc["Name"]?.ToString() ?? "";
                var cmdLine = proc["CommandLine"]?.ToString() ?? "";
                var ws = proc["WorkingSetSize"] != null ? Convert.ToInt64(proc["WorkingSetSize"]) : 0L;

                // Получаем владельца процесса (требует отдельного запроса)
                var userName = await GetProcessOwnerAsync(scope, pid, ct);

                info.Processes.Add(new RemoteAppProcessInfo
                {
                    Pid = pid,
                    UserName = userName,
                    ProcessName = procName,
                    CommandLine = ShortenCommandLine(cmdLine),
                    MemoryMb = ws / 1_048_576 // байты -> МБ
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("WorkResources: WMI ошибка на {host}: {msg}", host, ex.Message);
            info.RdpStatus = "WMI Error";
        }

        // 5. Алерты CPU/RAM/Disk (через существующую систему)
        var alertConfig = _configuration.GetSection("ZabbixMetrics").Get<ZabbixMetricsConfig>()
                          ?? _configuration.GetSection("Monitoring:ZabbixMetrics").Get<ZabbixMetricsConfig>()
                          ?? new();

        // Создаём временный ServerMetrics для передачи в ResourceAlertService
        var serverMetrics = new ServerMetrics
        {
            Server = host,
            CpuLoad = info.CpuLoad,
            FreeRamMb = info.FreeRamMb,
            TotalRamMb = info.TotalRamMb,
            Disks = info.Disks
        };
        _alertService.ProcessMetrics(serverMetrics, alertConfig);
        info.ActiveAlerts = serverMetrics.ActiveAlerts;
        info.CriticalAlerts = serverMetrics.CriticalAlerts;

        return info;
    }

    /// <summary>Извлекает имя базы данных из командной строки процесса 1С (/IBName, /S или /F).</summary>
    private static string ShortenCommandLine(string cmdLine)
    {
        if (string.IsNullOrEmpty(cmdLine)) return cmdLine;

        // 1. Проверяем /IBName (имя базы в списке)
        var ibMatch = System.Text.RegularExpressions.Regex.Match(cmdLine,
            @"/IBName\s*""([^""]*)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (ibMatch.Success && !string.IsNullOrWhiteSpace(ibMatch.Groups[1].Value))
        {
            return ibMatch.Groups[1].Value.Trim();
        }

        var ibNoQuotesMatch = System.Text.RegularExpressions.Regex.Match(cmdLine,
            @"/IBName\s+([^\s""/]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (ibNoQuotesMatch.Success && !string.IsNullOrWhiteSpace(ibNoQuotesMatch.Groups[1].Value))
        {
            return ibNoQuotesMatch.Groups[1].Value.Trim();
        }

        // 2. Проверяем /S (серверный режим подключения)
        var sMatch = System.Text.RegularExpressions.Regex.Match(cmdLine,
            @"/S\s*""([^""]*)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string? connStr = null;
        if (sMatch.Success)
        {
            connStr = sMatch.Groups[1].Value;
        }
        else
        {
            var sNoQuotesMatch = System.Text.RegularExpressions.Regex.Match(cmdLine,
                @"/S\s+([^\s""/]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (sNoQuotesMatch.Success)
            {
                connStr = sNoQuotesMatch.Groups[1].Value;
            }
        }

        if (!string.IsNullOrEmpty(connStr))
        {
            connStr = connStr.Trim();
            // Вычленяем имя базы из строки подключения "server\db" или "server/db"
            var lastSlashIdx = connStr.LastIndexOfAny(['\\', '/']);
            if (lastSlashIdx >= 0 && lastSlashIdx < connStr.Length - 1)
            {
                return connStr.Substring(lastSlashIdx + 1);
            }
            return connStr;
        }

        // 3. Проверяем /F (файловый режим подключения)
        var fMatch = System.Text.RegularExpressions.Regex.Match(cmdLine,
            @"/F\s*""([^""]*)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string? filePath = null;
        if (fMatch.Success)
        {
            filePath = fMatch.Groups[1].Value;
        }
        else
        {
            var fNoQuotesMatch = System.Text.RegularExpressions.Regex.Match(cmdLine,
                @"/F\s+([^\s""/]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (fNoQuotesMatch.Success)
            {
                filePath = fNoQuotesMatch.Groups[1].Value;
            }
        }

        if (!string.IsNullOrEmpty(filePath))
        {
            filePath = filePath.Trim().TrimEnd('\\', '/');
            // Вычленяем имя последней директории
            var lastSlashIdx = filePath.LastIndexOfAny(['\\', '/']);
            if (lastSlashIdx >= 0 && lastSlashIdx < filePath.Length - 1)
            {
                return filePath.Substring(lastSlashIdx + 1);
            }
            return filePath;
        }

        return "—";
    }

    private async Task<string> GetProcessOwnerAsync(ManagementScope scope, int pid, CancellationToken ct)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(scope,
                new ObjectQuery($"SELECT * FROM Win32_Process WHERE ProcessId = {pid}"));
            foreach (ManagementObject proc in searcher.Get())
            {
                var args = new object[] { "", "" };
                var result = (uint)proc.InvokeMethod("GetOwner", args);
                if (result == 0 && args[0] is string user && !string.IsNullOrEmpty(user))
                {
                    var domain = args[1] as string ?? "";
                    return string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
                }
            }
        }
        catch
        {
            // GetOwner может не сработать из-за прав — возвращаем "?"
        }
        return "?";
    }

    private static async Task<bool> PingHostAsync(string host)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, 3000);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> CheckRdpPortWithRetriesAsync(string host)
    {
        var retryCount = _cfg.WorkResources?.RdpRetryCount > 0 ? _cfg.WorkResources.RdpRetryCount : 3;
        var timeoutMs = _cfg.WorkResources?.RdpConnectTimeoutMs > 0 ? _cfg.WorkResources.RdpConnectTimeoutMs : 2000;

        string lastResult = "Closed";
        for (int i = 0; i < retryCount; i++)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                var connectTask = tcp.ConnectAsync(host, 3389);
                if (await Task.WhenAny(connectTask, Task.Delay(timeoutMs)) == connectTask)
                {
                    if (tcp.Connected)
                        return "Open";
                    lastResult = "Closed";
                }
                else
                {
                    lastResult = "Timeout";
                }
            }
            catch (Exception ex)
            {
                lastResult = "Closed";
                _logger.LogDebug("Попытка RDP {attempt}/{total} для {host} завершилась ошибкой: {msg}", i + 1, retryCount, host, ex.Message);
            }

            if (i < retryCount - 1)
            {
                await Task.Delay(500); // Небольшая пауза между попытками
            }
        }
        return lastResult;
    }

    private ManagementScope CreateScope(string host)
    {
        var scope = new ManagementScope($@"\\{host}\root\cimv2");

        // Ищем учётные данные: сначала для конкретного хоста, затем wildcard "*"
        ServerCredentials? creds = null;
        if (_cfg.ServerCredentials != null)
        {
            if (_cfg.ServerCredentials.TryGetValue(host, out var hostCreds) && !string.IsNullOrEmpty(hostCreds.Username))
                creds = hostCreds;
            else if (_cfg.ServerCredentials.TryGetValue("*", out var wildcardCreds) && !string.IsNullOrEmpty(wildcardCreds.Username))
                creds = wildcardCreds;
        }

        if (creds != null)
        {
            var username = creds.Username;
            if (username.StartsWith(@".\", StringComparison.Ordinal))
            {
                username = username.Substring(2);
                scope.Options.Username = username;
                scope.Options.Password = creds.Password;
                scope.Options.Authentication = AuthenticationLevel.PacketPrivacy;
                scope.Options.Impersonation = ImpersonationLevel.Impersonate;
            }
            else
            {
                scope.Options.Username = creds.Username;
                scope.Options.Password = creds.Password;
                scope.Options.Authority = $"ntlmdomain:{host}";
                scope.Options.Authentication = AuthenticationLevel.PacketPrivacy;
                scope.Options.Impersonation = ImpersonationLevel.Impersonate;
            }
        }
        return scope;
    }
}