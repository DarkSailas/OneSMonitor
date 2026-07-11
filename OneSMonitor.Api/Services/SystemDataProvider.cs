using System.Management;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

public class SystemDataProvider(
    ILogger<SystemDataProvider> logger,
    IOptions<OneSMonitorConfig> options) : ISystemDataProvider
{
    private readonly OneSMonitorConfig _cfg = options.Value;
    private readonly ConcurrentDictionary<string, int> _servicePidCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Создаёт ManagementScope для указанного хоста, с учётными данными из конфигурации (если указаны).</summary>
    private ManagementScope CreateScope(string host)
    {
        var scope = new ManagementScope($@"\\{host}\root\cimv2");
        if (_cfg.ServerCredentials != null && _cfg.ServerCredentials.TryGetValue(host, out var creds)
            && !string.IsNullOrEmpty(creds.Username))
        {
            // Для локальных учёток (.\username) обрезаем префикс и не указываем Authority
            var username = creds.Username;
            if (username.StartsWith(@".\", StringComparison.Ordinal))
            {
                username = username.Substring(2);
                scope.Options.Username = username;
                scope.Options.Password = creds.Password;
                // Локальная учётка — Authority не нужен, используем Negotiate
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

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task<List<ServiceStatus>> GetServiceStatusesAsync(string host, string environment, CancellationToken ct, bool licenceOnly = false)
    {
        var results = new List<ServiceStatus>();
        try
        {
            var scope = CreateScope(host);
            scope.Options.Timeout = TimeSpan.FromSeconds(5);
            
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            ObjectQuery query;
            if (licenceOnly)
            {
                if (_cfg.LicenceServiceNames.Count == 0) return results;
                var likeList = string.Join(" OR ", _cfg.LicenceServiceNames
                    .Select(n => $"Name LIKE '{n.Replace("'", "''")}%' OR DisplayName LIKE '{n.Replace("'", "''")}%'"));
                query = new ObjectQuery($"SELECT * FROM Win32_Service WHERE {likeList}");
            }
            else
            {
                // Поддержка "1C" (латиница), "1С" (кириллица), паттерна "1C:RAS_" и службы мониторинга
                var appSvcFilter = !string.IsNullOrEmpty(_cfg.AppServiceName) ? $" OR Name = '{_cfg.AppServiceName.Replace("'", "''")}'" : "";
                query = new ObjectQuery($"SELECT * FROM Win32_Service WHERE Name LIKE '1C:Enterprise%' OR Name LIKE '1C_Enterprise%' OR Name LIKE '1C:RAS_%' OR Name LIKE '1С:RAS_%' OR (Name LIKE '%ras%' AND (Name LIKE '%1C%' OR Name LIKE '%1С%')) OR (DisplayName LIKE '%ras%' AND (DisplayName LIKE '%1C%' OR DisplayName LIKE '%1С%')){appSvcFilter}");
            }

            using var searcher = new ManagementObjectSearcher(scope, query);
            foreach (ManagementObject service in searcher.Get())
            {
                var displayName = service["DisplayName"]?.ToString() ?? "";
                var serviceName = service["Name"]?.ToString() ?? "";

                if (!licenceOnly && _cfg.ServiceNameExcludes.Any(ex =>
                    displayName.Contains(ex, StringComparison.OrdinalIgnoreCase) ||
                    serviceName.Contains(ex, StringComparison.OrdinalIgnoreCase)))
                    continue;

                int? currentPid = service["ProcessId"] != null ? Convert.ToInt32(service["ProcessId"]) : null;
                bool restarted = false;
                var cacheKey = $"{host}:{serviceName}";

                if (currentPid is > 0)
                {
                    if (_servicePidCache.TryGetValue(cacheKey, out var oldPid))
                    {
                        if (oldPid != currentPid.Value) restarted = true;
                    }
                    _servicePidCache[cacheKey] = currentPid.Value;
                }
                else _servicePidCache.TryRemove(cacheKey, out _);

                results.Add(new ServiceStatus
                {
                    ServiceName = serviceName,
                    DisplayName = displayName,
                    Status = service["State"]?.ToString() == "Running" ? 1 : 0,
                    State = service["State"]?.ToString() ?? "",
                    Pid = currentPid,
                    Restarted = restarted,
                    Server = host,
                    Environment = environment
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("WMI Service Error on {host}: {msg}", host, ex.Message);
        }
        return results;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task<(bool Success, string Message)> ControlServiceAsync(string host, string serviceName, string action, CancellationToken ct)
    {
        try
        {
            var scope = CreateScope(host);
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

            var query = new ObjectQuery($"SELECT * FROM Win32_Service WHERE Name = '{serviceName.Replace("'", "''")}'");
            using var searcher = new ManagementObjectSearcher(scope, query);
            var svc = searcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (svc == null)
                return (false, $"Служба '{serviceName}' не найдена на {host}");

            uint result = 99u;
            var actionLower = action.ToLowerInvariant();
            
            if (actionLower == "start")
            {
                var res = svc.InvokeMethod("StartService", null);
                result = res != null ? (uint)res : 99u;
            }
            else if (actionLower == "stop")
            {
                var res = svc.InvokeMethod("StopService", null);
                result = res != null ? (uint)res : 99u;
            }
            else if (actionLower == "restart")
            {
                result = await RestartServiceAsync(svc);
            }

            return result == 0
                ? (true, $"{action} выполнено: {serviceName} на {host}")
                : (false, $"{action} завершилось с кодом {result}: {serviceName} на {host}");
        }
        catch (Exception ex)
        {
            logger.LogWarning("WMI Control Error on {host}: {msg}", host, ex.Message);
            return (false, ex.Message);
        }
    }

    private static async Task<uint> RestartServiceAsync(ManagementObject svc)
    {
        svc.InvokeMethod("StopService", null);
        await Task.Delay(2000);
        var res = svc.InvokeMethod("StartService", null);
        return res != null ? (uint)res : 99u;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task<ServiceRestartResult> RestartWithCleanupAsync(string host, string serviceName, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var log = new List<string>();
        var deleted = new List<string>();
        bool success = false;

        try
        {
            var scope = CreateScope(host);
            scope.Options.Timeout = TimeSpan.FromSeconds(15);
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(15), ct);

            var svcQuery = new ObjectQuery($"SELECT * FROM Win32_Service WHERE Name = '{serviceName.Replace("'", "''")}'");
            using var svcSearcher = new ManagementObjectSearcher(scope, svcQuery);
            var svc = svcSearcher.Get().Cast<ManagementObject>().FirstOrDefault()
                ?? throw new InvalidOperationException($"Служба '{serviceName}' не найдена");

            var pathName = svc["PathName"]?.ToString() ?? "";
            var startName = svc["StartName"]?.ToString() ?? "";
            var pid = Convert.ToInt32(svc["ProcessId"]);
            log.Add($"Служба найдена. PID={pid}, StartName={startName}");

            var portMatch = System.Text.RegularExpressions.Regex.Match(pathName, @"(?:--regport|--port)\s+(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string? regDir = null;

            if (portMatch.Success)
            {
                var port = portMatch.Groups[1].Value;
                var exePath = pathName.Trim('"').Split('"')[0].Trim();
                var drive = exePath.Length >= 2 ? exePath[..2] : "C:";
                var uncDrive = $@"\\{host}\{drive[0]}$";

                var candidates = new[]
                {
                    Path.Combine(uncDrive, "1C_Server_Productions", $"reg_{port}"),
                    Path.Combine(uncDrive, "1C_Server", $"reg_{port}"),
                    Path.Combine(uncDrive, "1cv8", $"reg_{port}"),
                };

                regDir = candidates.FirstOrDefault(Directory.Exists);
                if (regDir == null && Directory.Exists(uncDrive))
                {
                    regDir = Directory.EnumerateDirectories(uncDrive, $"reg_{port}", SearchOption.AllDirectories).FirstOrDefault();
                }

                if (regDir != null) log.Add($"Регкаталог: {regDir}");
                else log.Add($"⚠ Регкаталог reg_{port} не найден");
            }

            string? tempPath = startName.Contains('\\') ? $@"\\{host}\C$\Users\{startName.Split('\\')[1]}\AppData\Local\Temp" : $@"\\{host}\C$\Windows\Temp";
            log.Add($"Temp-путь: {tempPath}");

            log.Add("Остановка службы...");
            svc.InvokeMethod("StopService", null);
            await Task.Delay(30_000, ct);

            if (pid > 0)
            {
                var procQuery = new ObjectQuery($"SELECT * FROM Win32_Process WHERE ProcessId = {pid}");
                using var procSearcher = new ManagementObjectSearcher(scope, procQuery);
                var proc = procSearcher.Get().Cast<ManagementObject>().FirstOrDefault();
                if (proc != null)
                {
                    log.Add($"Принудительное завершение PID={pid}...");
                    proc.InvokeMethod("Terminate", null);
                    await Task.Delay(5000, ct);
                }
            }

            if (!string.IsNullOrEmpty(tempPath) && Directory.Exists(tempPath))
            {
                var count = 0;
                foreach (var f in Directory.EnumerateFileSystemEntries(tempPath))
                {
                    try
                    {
                        if (File.Exists(f)) File.Delete(f);
                        else Directory.Delete(f, true);
                        count++;
                    }
                    catch { }
                }
                log.Add($"Temp очищена: {count} эл.");
                deleted.Add(tempPath);
            }

            if (regDir != null)
            {
                foreach (var cp in new[] { Path.Combine(regDir, "STT"), Path.Combine(regDir, "CN") })
                {
                    try { if (Directory.Exists(cp)) { Directory.Delete(cp, true); log.Add($"Удалён кэш: {Path.GetFileName(cp)}"); deleted.Add(cp); } }
                    catch { }
                }
                try { 
                    foreach (var d in Directory.EnumerateDirectories(regDir, "snccntx*")) { Directory.Delete(d, true); log.Add($"Удалён: {Path.GetFileName(d)}"); deleted.Add(d); }
                } catch { }
            }

            log.Add("Запуск службы...");
            using var svcSearcherFinal = new ManagementObjectSearcher(scope, svcQuery);
            var svcFinal = svcSearcherFinal.Get().Cast<ManagementObject>().FirstOrDefault();
            svcFinal?.InvokeMethod("StartService", null);
            await Task.Delay(15_000, ct);

            var state = svcFinal?["State"]?.ToString() ?? "unknown";
            success = state == "Running";
            log.Add(success ? "✓ Служба запущена" : $"✗ Ошибка запуска (State={state})");
        }
        catch (Exception ex)
        {
            log.Add($"[FATAL] {ex.Message}");
            logger.LogError(ex, "RestartWithCleanup Error {host} {svc}", host, serviceName);
        }

        sw.Stop();
        return new ServiceRestartResult(success, [.. log], [.. deleted], null, [], sw.ElapsedMilliseconds);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task<ServerMetrics> GetServerMetricsAsync(string host, CancellationToken ct)
    {
        var metrics = new ServerMetrics { Server = host };
        try
        {
            var scope = CreateScope(host);
            scope.Options.Timeout = TimeSpan.FromSeconds(5);
            await Task.Run(() => scope.Connect(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            using var cpuSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT LoadPercentage FROM Win32_Processor"));
            var cpuLoads = cpuSearcher.Get().Cast<ManagementObject>().Select(o => Convert.ToInt32(o["LoadPercentage"])).ToList();
            metrics.CpuLoad = cpuLoads.Any() ? (int)cpuLoads.Average() : 0;

            using var ramSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT FreePhysicalMemory, TotalVisibleMemorySize, LastBootUpTime FROM Win32_OperatingSystem"));
            var os = ramSearcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (os != null)
            {
                metrics.FreeRamMb = Convert.ToInt64(os["FreePhysicalMemory"]) / 1024;
                metrics.TotalRamMb = Convert.ToInt64(os["TotalVisibleMemorySize"]) / 1024;
                if (os["LastBootUpTime"] is string lastBoot) metrics.UptimeSeconds = (long)(DateTime.Now - ManagementDateTimeConverter.ToDateTime(lastBoot)).TotalSeconds;
            }

            using var diskSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceID, VolumeName, FreeSpace, Size FROM Win32_LogicalDisk WHERE DriveType = 3"));
            foreach (ManagementObject disk in diskSearcher.Get())
            {
                metrics.Disks.Add(new DiskInfo { Name = disk["DeviceID"]?.ToString() ?? "", Label = disk["VolumeName"]?.ToString() ?? "", FreeGb = Convert.ToInt64(disk["FreeSpace"]) / 1_073_741_824, SizeGb = Convert.ToInt64(disk["Size"]) / 1_073_741_824 });
            }
        }
        catch (Exception ex) { logger.LogWarning("WMI Metrics Error on {host}: {msg}", host, ex.Message); }
        return metrics;
    }
}
