using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.SignalR;
using OneSMonitor.Api.Hubs;

namespace OneSMonitor.Api.Services;

public interface IZabbixReportService
{
    Task ReportAsync(MonitoringReportContext context, CancellationToken ct);
    object GetStatusPayload();
}

public record MonitoringReportContext(
    List<InfoBaseStatus> Databases,
    List<ServiceStatus> Services,
    List<WorkerProcessInfo> Processes,
    List<SessionDetail> Sessions,
    List<LockInfo> Locks,
    List<ServerMetrics> ServerMetrics,
    Dictionary<string, int> ClusterStatus,
    ConcurrentDictionary<string, int> ClusterErrorState,
    double CycleDuration,
    List<RasServiceInfo>? RasServices = null,
    AppServiceInfo? AppService = null,
    int TotalDumps = 0,
    int HealthScore = 100,
    int TotalAlerts = 0
);

public class ZabbixReportService(
    IZabbixSender zabbixSender,
    IOptions<OneSMonitorConfig> config,
    IHubContext<MonitoringHub> hubContext,
    IWorkResourcesService workResourcesService,
    ILogger<ZabbixReportService> logger) : IZabbixReportService
{
    private readonly OneSMonitorConfig _config = config.Value;
    private static readonly JsonSerializerOptions _indentedJson = new() { WriteIndented = true };

    private long _lastReportTimeTicks = DateTime.MinValue.Ticks;
    private long _lastDetailedTimeTicks = DateTime.MinValue.Ticks;
    private long _lastLldTimeTicks = DateTime.MinValue.Ticks;

    private readonly ConcurrentDictionary<string, (int Status, int FlappingCount)> _statusCache = new();
    private readonly ConcurrentQueue<ZabbixPacketInfo> _history = new();
    private string? _lastJson;
    private ZabbixPacketInfo? _lastPacket;
    private long _heartbeatCounter = 0;

    public async Task ReportAsync(MonitoringReportContext ctx, CancellationToken ct)
    {
        var zabbixHost = _config.Zabbix?.DefaultHostName ?? "one_s_monitor";
        var interval = _config.ZabbixReportIntervalSeconds <= 0 ? 60 : _config.ZabbixReportIntervalSeconds;
        var detailedInterval = _config.ZabbixDetailedReportIntervalSeconds <= 0 ? 300 : _config.ZabbixDetailedReportIntervalSeconds;
        var lldIntervalMin = _config.ZabbixLldIntervalMinutes <= 0 ? 60 : _config.ZabbixLldIntervalMinutes;

        var nowTicks = DateTime.UtcNow.Ticks;
        var lastTicks = Interlocked.Read(ref _lastReportTimeTicks);

        var intervalTicks = TimeSpan.FromSeconds(interval).Ticks - TimeSpan.FromSeconds(2).Ticks;

        if ((nowTicks - lastTicks) < intervalTicks) return;

        bool isDetailed = (nowTicks - Interlocked.Read(ref _lastDetailedTimeTicks)) >= TimeSpan.FromSeconds(detailedInterval).Ticks;
        bool isLldTime  = (nowTicks - Interlocked.Read(ref _lastLldTimeTicks))     >= TimeSpan.FromMinutes(lldIntervalMin).Ticks;
        
        var metrics = new List<(string Key, object Value)>();

        bool isFirstReport = lastTicks == DateTime.MinValue.Ticks;

        if (isFirstReport)
            metrics.Add(("1c.monitor.up", 1));

        double cycleDuration = ctx.CycleDuration;
        metrics.Add(("1c.monitor.cycle_time", Math.Round(cycleDuration, 2)));

        int dbErrors = ctx.Databases.Count(d => d.Status == 0);
        int dbInaccessible = ctx.Databases.Count(d => !d.IsAccessible);
        int svcErrors = ctx.Services.Count(s => s.Status == 0);
        int rasErrors = ctx.RasServices?.Count(r => r.Status == 0) ?? 0;

        var wrMachines = workResourcesService.GetCurrentState() ?? new List<WorkResourceMachineInfo>();
        int wrErrors = wrMachines.Count(m => !m.IsOnline || !string.Equals(m.RdpStatus, "Open", StringComparison.OrdinalIgnoreCase) || m.CriticalAlerts.Count > 0);

        metrics.Add(("1c.databases.errors", dbErrors));
        metrics.Add(("1c.databases.inaccessible", dbInaccessible));
        metrics.Add(("1c.services.errors", svcErrors));
        metrics.Add(("1c.ras.errors", rasErrors));
        metrics.Add(("1c.workresources.errors", wrErrors));
        metrics.Add(("1c.monitor.error", (ctx.ClusterErrorState.Values.Any(v => v > 0) || dbErrors > 0 || dbInaccessible > 0 || svcErrors > 0 || rasErrors > 0) ? 1 : 0));

        metrics.Add(("1c.health.score", ctx.HealthScore));
        metrics.Add(("1c.health.total_alerts", ctx.TotalAlerts));
        metrics.Add(("1c.dumps.count", ctx.TotalDumps));

        int hungSessionsCount = ctx.Sessions.Count(s => s.DurationCurrent > 86400);
        metrics.Add(("1c.sessions.hung", hungSessionsCount));

        metrics.Add(("1c.monitor.heartbeat", Interlocked.Increment(ref _heartbeatCounter)));

        if (isDetailed)
        {
            metrics.Add(("1c.databases.total", ctx.Databases.Count));
            metrics.Add(("1c.sessions.total", ctx.Sessions.Count));
            metrics.Add(("1c.locks.total", ctx.Locks.Count));

            var idleTotal = ctx.Databases.Sum(d => d.IdleSessionsCount);
            metrics.Add(("1c.sessions.idle", idleTotal));

            Interlocked.Exchange(ref _lastDetailedTimeTicks, DateTime.UtcNow.Ticks);
        }

        if (isLldTime)
        {
            metrics.Add(("1c.databases.discovery", GenerateDbLld(ctx.Databases)));
            metrics.Add(("1c.services.discovery", GenerateSvcLld(ctx.Services)));
            metrics.Add(("1c.ras.discovery", GenerateRasLld(ctx.RasServices)));
            metrics.Add(("1c.workresources.discovery", GenerateWrLld(wrMachines)));
            Interlocked.Exchange(ref _lastLldTimeTicks, DateTime.UtcNow.Ticks);
        }

        var throttlingThreshold = _config.ZabbixThrottlingThreshold <= 0 ? 3 : _config.ZabbixThrottlingThreshold;

        foreach (var svc in ctx.Services)
        {
            var key = $"1c.service.status[{svc.Server},{svc.ServiceName}]";
            if (ShouldReportMetric(key, svc.Status, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((key, svc.Status));

            if (svc.Pid.HasValue)
            {
                var pidKey = $"1c.service.pid[{svc.Server},{svc.ServiceName}]";
                metrics.Add((pidKey, svc.Pid.Value));
            }

            if (svc.Restarted)
            {
                var restartedKey = $"1c.service.restarted[{svc.Server},{svc.ServiceName}]";
                metrics.Add((restartedKey, 1));
            }
        }

        if (ctx.RasServices != null)
        {
            foreach (var ras in ctx.RasServices)
            {
                var rasKey = $"1c.ras.status[{ras.Server},{ras.Port}]";
                if (ShouldReportMetric(rasKey, ras.Status, throttlingThreshold, isCriticalMetric: true))
                    metrics.Add((rasKey, ras.Status));
            }
        }

        foreach (var kvp in ctx.ClusterStatus)
        {
            var cKey = $"1c.cluster.status[{kvp.Key}]";
            if (ShouldReportMetric(cKey, kvp.Value, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((cKey, kvp.Value));
        }

        if (ctx.AppService != null)
        {
            var appKey = $"1c.appservice.status[{ctx.AppService.Server},{ctx.AppService.ServiceName}]";
            if (ShouldReportMetric(appKey, ctx.AppService.Status, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((appKey, ctx.AppService.Status));
        }

        foreach (var db in ctx.Databases)
        {
            var key = $"1c.db.status[{db.Name}]";
            if (ShouldReportMetric(key, db.Status, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((key, db.Status));

            var accKey = $"1c.db.accessible[{db.Name}]";
            int accVal = db.IsAccessible ? 1 : 0;
            if (ShouldReportMetric(accKey, accVal, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((accKey, accVal));

            if (isDetailed)
            {
                metrics.Add(($"1c.db.sessions[{db.Name}]", db.SessionCount));
                metrics.Add(($"1c.db.sessions.heavy[{db.Name}]", db.HeavySessionsCount));
                metrics.Add(($"1c.db.sessions.idle[{db.Name}]", db.IdleSessionsCount));
                metrics.Add(($"1c.db.connections[{db.Name}]", db.ConnectionCount));
                if (db.FailedJobsCount > 0)
                    metrics.Add(($"1c.db.jobs.failed[{db.Name}]", db.FailedJobsCount));
            }

            bool isProdAndNotExcluded = string.Equals(db.Environment, "PROD", StringComparison.OrdinalIgnoreCase) &&
                (_config.ExcludedDatabases == null || !_config.ExcludedDatabases.Contains(db.Name, StringComparer.OrdinalIgnoreCase));

            if (isProdAndNotExcluded)
            {
                var sLockKey = $"1c.db.sessions_lock[{db.Name}]";
                var sLockVal = string.Equals(db.SessionsDeny, "on", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                metrics.Add((sLockKey, sLockVal));

                var jLockKey = $"1c.db.jobs_lock[{db.Name}]";
                var jLockVal = string.Equals(db.ScheduledJobsDeny, "on", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                metrics.Add((jLockKey, jLockVal));
            }
        }

        foreach (var m in ctx.ServerMetrics)
        {
            var server = m.Server;

            if (m.UptimeSeconds > 0)
                metrics.Add(($"1c.server.uptime[{server}]", m.UptimeSeconds));

            var cpuCritVal = m.CriticalAlerts.Contains("CPU_Critical") ? 1 : 0;
            var cpuWarnVal = m.ActiveAlerts.Contains("CPU") ? 1 : 0;
            
            var cpuCritKey = $"1c.server.cpu.critical[{server}]";
            if (ShouldReportMetric(cpuCritKey, cpuCritVal, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((cpuCritKey, cpuCritVal));

            var cpuWarnKey = $"1c.server.cpu.warning[{server}]";
            if (ShouldReportMetric(cpuWarnKey, cpuWarnVal, throttlingThreshold))
                metrics.Add((cpuWarnKey, cpuWarnVal));

            var ramCritVal = m.CriticalAlerts.Contains("RAM_Critical") ? 1 : 0;
            var ramWarnVal = m.ActiveAlerts.Contains("RAM") ? 1 : 0;

            var ramCritKey = $"1c.server.ram.critical[{server}]";
            if (ShouldReportMetric(ramCritKey, ramCritVal, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((ramCritKey, ramCritVal));

            var ramWarnKey = $"1c.server.ram.warning[{server}]";
            if (ShouldReportMetric(ramWarnKey, ramWarnVal, throttlingThreshold))
                metrics.Add((ramWarnKey, ramWarnVal));

            foreach (var disk in m.Disks)
            {
                metrics.Add(($"system.disk.free[{server},{disk.Name}]", (double)disk.FreeGb));

                var diskWarnKey = $"1c.server.disk.warning[{server},{disk.Name}]";
                var diskWarnVal = m.ActiveAlerts.Contains($"Disk {disk.Name}") ? 1 : 0;
                if (ShouldReportMetric(diskWarnKey, diskWarnVal, throttlingThreshold))
                    metrics.Add((diskWarnKey, diskWarnVal));

                var diskCritKey = $"1c.server.disk.critical[{server},{disk.Name}]";
                var diskCritVal = m.CriticalAlerts.Contains($"Disk {disk.Name}_Critical") ? 1 : 0;
                if (ShouldReportMetric(diskCritKey, diskCritVal, throttlingThreshold, isCriticalMetric: true))
                    metrics.Add((diskCritKey, diskCritVal));
            }
        }

        foreach (var m in wrMachines)
        {
            var server = m.Server;

            var rdpStatusVal = string.Equals(m.RdpStatus, "Open", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            var rdpKey = $"1c.workresource.rdp.status[{server}]";
            if (ShouldReportMetric(rdpKey, rdpStatusVal, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((rdpKey, rdpStatusVal));

            metrics.Add(($"1c.workresource.sessions.active[{server}]", m.Processes.Count));

            if (m.UptimeSeconds > 0)
                metrics.Add(($"1c.server.uptime[{server}]", m.UptimeSeconds));

            var cpuCritVal = m.CriticalAlerts.Contains("CPU_Critical") ? 1 : 0;
            var cpuWarnVal = m.ActiveAlerts.Contains("CPU") ? 1 : 0;

            var cpuCritKey = $"1c.server.cpu.critical[{server}]";
            if (ShouldReportMetric(cpuCritKey, cpuCritVal, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((cpuCritKey, cpuCritVal));

            var cpuWarnKey = $"1c.server.cpu.warning[{server}]";
            if (ShouldReportMetric(cpuWarnKey, cpuWarnVal, throttlingThreshold))
                metrics.Add((cpuWarnKey, cpuWarnVal));

            var ramCritVal = m.CriticalAlerts.Contains("RAM_Critical") ? 1 : 0;
            var ramWarnVal = m.ActiveAlerts.Contains("RAM") ? 1 : 0;

            var ramCritKey = $"1c.server.ram.critical[{server}]";
            if (ShouldReportMetric(ramCritKey, ramCritVal, throttlingThreshold, isCriticalMetric: true))
                metrics.Add((ramCritKey, ramCritVal));

            var ramWarnKey = $"1c.server.ram.warning[{server}]";
            if (ShouldReportMetric(ramWarnKey, ramWarnVal, throttlingThreshold))
                metrics.Add((ramWarnKey, ramWarnVal));

            foreach (var disk in m.Disks)
            {
                metrics.Add(($"system.disk.free[{server},{disk.Name}]", (double)disk.FreeGb));

                var diskWarnKey = $"1c.server.disk.warning[{server},{disk.Name}]";
                var diskWarnVal = m.ActiveAlerts.Contains($"Disk {disk.Name}") ? 1 : 0;
                if (ShouldReportMetric(diskWarnKey, diskWarnVal, throttlingThreshold))
                    metrics.Add((diskWarnKey, diskWarnVal));

                var diskCritKey = $"1c.server.disk.critical[{server},{disk.Name}]";
                var diskCritVal = m.CriticalAlerts.Contains($"Disk {disk.Name}_Critical") ? 1 : 0;
                if (ShouldReportMetric(diskCritKey, diskCritVal, throttlingThreshold, isCriticalMetric: true))
                    metrics.Add((diskCritKey, diskCritVal));
            }
        }

        if (metrics.Count > 0)
        {
            var useCompression = _config.Zabbix?.ZabbixCompressionEnabled ?? true;
            var sendStartSw = System.Diagnostics.Stopwatch.StartNew();
            var res = await zabbixSender.SendBatchMetricsAsync(zabbixHost, metrics, useCompression);
            sendStartSw.Stop();
            var sendDurationSec = sendStartSw.Elapsed.TotalSeconds;
            
            logger.LogDebug("Пакет метрик отправлен в Zabbix: {count} шт", metrics.Count);

            metrics.Add(("zabbix.sender.payload_size", res.SizeBytes));

            var packet = new ZabbixPacketInfo {
                Timestamp = DateTime.Now,
                Count = metrics.Count,
                Duration = Math.Round(ctx.CycleDuration, 1),
                SendDuration = Math.Round(sendDurationSec, 1),
                SizeBytes = res.SizeBytes,
                Status = res.Success ? "OK" : "Error"
            };
            _history.Enqueue(packet);
            while (_history.Count > 20) _history.TryDequeue(out _);

            _lastJson = JsonSerializer.Serialize(new {
                request = "sender data",
                data = metrics.Select(m => new { host = zabbixHost, key = m.Key, value = m.Value?.ToString() }).ToArray()
            }, _indentedJson);
            _lastPacket = packet;

            await hubContext.Clients.All.SendAsync("UpdateZabbixStatus", new {
                lastTime = packet.Timestamp.ToString("HH:mm:ss"),
                duration = packet.Duration,
                sendDuration = packet.SendDuration,
                lastSizeBytes = packet.SizeBytes,
                status = packet.Status,
                lastJson = _lastJson,
                zabbixServer = _config.Zabbix?.Server ?? "N/A",
                history = _history.Select(h => new {
                    timestamp = h.Timestamp.ToString("HH:mm:ss"),
                    count = h.Count,
                    duration = h.Duration,
                    sendDuration = h.SendDuration,
                    sizeBytes = h.SizeBytes,
                    status = h.Status
                }).ToList()
            }, ct);
        }
        
        Interlocked.Exchange(ref _lastReportTimeTicks, DateTime.UtcNow.Ticks);
    }

    private bool ShouldReportMetric(string key, int currentStatus, int threshold, bool isCriticalMetric = false)
    {
        if (isCriticalMetric && currentStatus == 0)
        {
            _statusCache[key] = (currentStatus, 0);
            return true;
        }

        if (!_statusCache.TryGetValue(key, out var cached))
        {
            _statusCache[key] = (currentStatus, 0);
            return true;
        }

        if (cached.Status == currentStatus)
        {
            if (cached.FlappingCount > 0)
                _statusCache[key] = (currentStatus, 0);
            return true;
        }

        var newCount = cached.FlappingCount + 1;
        if (newCount >= threshold)
        {
            _statusCache[key] = (currentStatus, 0);
            logger.LogInformation("Zabbix Throttling: статус для {key} изменился на {status} после {count} попыток.", key, currentStatus, newCount);
            return true;
        }

        _statusCache[key] = (cached.Status, newCount);
        logger.LogWarning("Zabbix Throttling: дребезг (flapping) для {key} обнаружен. Отправка подавлена (попытка {count}/{total})", key, newCount, threshold);
        return false;
    }

    private string GenerateDbLld(List<InfoBaseStatus> dbs)
    {
        var data = dbs.Select(d => new { DBNAME = d.Name }).ToList();
        return JsonSerializer.Serialize(new { data });
    }

    private string GenerateSvcLld(List<ServiceStatus> svcs)
    {
        var data = svcs.Select(s => new { SVCNAME = s.ServiceName, SVCHOST = s.Server }).ToList();
        return JsonSerializer.Serialize(new { data });
    }

    private string GenerateRasLld(List<RasServiceInfo>? rasList)
    {
        var data = rasList?.Select(r => new { RASHOST = r.Server, RASPORT = r.Port }).ToList() ?? new();
        return JsonSerializer.Serialize(new { data });
    }

    private string GenerateWrLld(List<WorkResourceMachineInfo> machines)
    {
        var data = machines.Select(m => new { WRHOST = m.Server }).ToList();
        return JsonSerializer.Serialize(new { data });
    }

    public object GetStatusPayload()
    {
        return new
        {
            lastTime = _lastPacket?.Timestamp.ToString("HH:mm:ss"),
            duration = _lastPacket?.Duration,
            sendDuration = _lastPacket?.SendDuration,
            lastSizeBytes = _lastPacket?.SizeBytes,
            status = _lastPacket?.Status,
            lastJson = _lastJson,
            zabbixServer = _config.Zabbix?.Server ?? "N/A",
            zabbixHost = _config.Zabbix?.DefaultHostName ?? "N/A",
            zabbixInterval = _config.ZabbixReportIntervalSeconds <= 0 ? 60 : _config.ZabbixReportIntervalSeconds,
            zabbixHistory = _history.Select(h => new
            {
                timestamp = h.Timestamp.ToString("HH:mm:ss"),
                count = h.Count,
                duration = h.Duration,
                sendDuration = h.SendDuration,
                sizeBytes = h.SizeBytes,
                status = h.Status
            }).ToList()
        };
    }
}
