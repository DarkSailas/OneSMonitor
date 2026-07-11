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
    double CycleDuration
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


    // Время последних отправок — хранится как UTC-тики для Interlocked-операций
    private long _lastReportTimeTicks = DateTime.MinValue.Ticks;
    private long _lastDetailedTimeTicks = DateTime.MinValue.Ticks;
    private long _lastLldTimeTicks = DateTime.MinValue.Ticks;

    // Throttling-кэш: Key=MetricKey, Value=(LastStatus, FlappingCount)
    private readonly ConcurrentDictionary<string, (int Status, int FlappingCount)> _statusCache = new();

    // История для фронтенда
    private readonly ConcurrentQueue<ZabbixPacketInfo> _history = new();
    private string? _lastJson;
    private ZabbixPacketInfo? _lastPacket;

    // Счётчик heartbeat — инкрементируется каждый цикл. Zabbix: nodata(120) → Critical.
    private long _heartbeatCounter = 0;

    public async Task ReportAsync(MonitoringReportContext ctx, CancellationToken ct)
    {
        var zabbixHost = _config.Zabbix?.DefaultHostName ?? "one_s_monitor";
        var interval = _config.ZabbixReportIntervalSeconds <= 0 ? 60 : _config.ZabbixReportIntervalSeconds;
        var detailedInterval = _config.ZabbixDetailedReportIntervalSeconds <= 0 ? 300 : _config.ZabbixDetailedReportIntervalSeconds;
        var lldIntervalMin = _config.ZabbixLldIntervalMinutes <= 0 ? 60 : _config.ZabbixLldIntervalMinutes;

        var nowTicks = DateTime.UtcNow.Ticks;
        var lastTicks = Interlocked.Read(ref _lastReportTimeTicks);

        // Добавляем 2-секундный допуск (tolerance)
        // Если цикл вызвался на 50мс раньше 30 секунд, мы не должны его пропускать.
        var intervalTicks = TimeSpan.FromSeconds(interval).Ticks - TimeSpan.FromSeconds(2).Ticks;

        if ((nowTicks - lastTicks) < intervalTicks) return;

        bool isDetailed = (nowTicks - Interlocked.Read(ref _lastDetailedTimeTicks)) >= TimeSpan.FromSeconds(detailedInterval).Ticks;
        bool isLldTime  = (nowTicks - Interlocked.Read(ref _lastLldTimeTicks))     >= TimeSpan.FromMinutes(lldIntervalMin).Ticks;
        
        var metrics = new List<(string Key, object Value)>();

        // ====== FAST TIER: базовые метрики ======
        bool isFirstReport = lastTicks == DateTime.MinValue.Ticks;

        // Heartbeat при первом старте
        if (isFirstReport)
            metrics.Add(("1c.monitor.up", 1));

        // Время цикла (сек) - используем реальное время сбора
        double cycleDuration = ctx.CycleDuration;
        metrics.Add(("1c.monitor.cycle_time", Math.Round(cycleDuration, 2)));

        metrics.Add(("1c.databases.errors", ctx.Databases.Count(d => d.Status == 0)));
        metrics.Add(("1c.services.errors", ctx.Services.Count(s => s.Status == 0)));
        metrics.Add(("1c.monitor.error", ctx.ClusterErrorState.Values.Any(v => v > 0) ? 1 : 0));

        // Heartbeat: монотонно растущий счётчик, сигнализирует что мониторинг жив
        metrics.Add(("1c.monitor.heartbeat", Interlocked.Increment(ref _heartbeatCounter)));

        if (isDetailed)
        {
            metrics.Add(("1c.databases.total", ctx.Databases.Count));
            metrics.Add(("1c.sessions.total", ctx.Sessions.Count));
            metrics.Add(("1c.locks.total", ctx.Locks.Count));

            // Idle-сессии (суммарно по всем базам)
            var idleTotal = ctx.Databases.Sum(d => d.IdleSessionsCount);
            metrics.Add(("1c.sessions.idle", idleTotal));

            Interlocked.Exchange(ref _lastDetailedTimeTicks, DateTime.UtcNow.Ticks);
        }

        // Автообнаружение LLD
        if (isLldTime)
        {
            metrics.Add(("1c.databases.discovery", GenerateDbLld(ctx.Databases)));
            metrics.Add(("1c.services.discovery", GenerateSvcLld(ctx.Services)));
            Interlocked.Exchange(ref _lastLldTimeTicks, DateTime.UtcNow.Ticks);
        }

        var throttlingThreshold = _config.ZabbixThrottlingThreshold <= 0 ? 3 : _config.ZabbixThrottlingThreshold;

        // ====== СЛУЖБЫ: status + pid + restarted ======
        foreach (var svc in ctx.Services)
        {
            var key = $"1c.service.status[{svc.Server},{svc.ServiceName}]";
            if (ShouldReportMetric(key, svc.Status, throttlingThreshold))
                metrics.Add((key, svc.Status));

            // Идентификатор процесса (PID)
            if (svc.Pid.HasValue)
            {
                var pidKey = $"1c.service.pid[{svc.Server},{svc.ServiceName}]";
                metrics.Add((pidKey, svc.Pid.Value));
            }

            // Перезапуск (флаг взводится в ServiceStatus.Restarted)
            if (svc.Restarted)
            {
                var restartedKey = $"1c.service.restarted[{svc.Server},{svc.ServiceName}]";
                metrics.Add((restartedKey, 1));
            }
        }

        // ====== БАЗЫ ДАННЫХ ======
        foreach (var db in ctx.Databases)
        {
            var key = $"1c.db.status[{db.Name}]";
            if (ShouldReportMetric(key, db.Status, throttlingThreshold))
                metrics.Add((key, db.Status));
            if (isDetailed)
            {
                // Кол-во сессий в базе
                metrics.Add(($"1c.db.sessions[{db.Name}]", db.SessionCount));
                // Тяжёлые сессии (> 2ГБ RAM)
                metrics.Add(($"1c.db.sessions.heavy[{db.Name}]", db.HeavySessionsCount));
                // Общее кол-во подключений
                metrics.Add(($"1c.db.connections[{db.Name}]", db.ConnectionCount));
                if (db.FailedJobsCount > 0)
                    metrics.Add(($"1c.db.jobs.failed[{db.Name}]", db.FailedJobsCount));
            }

            // Блокировки начала сессий и регламентных заданий: только для PROD и не в исключениях
            bool isProdAndNotExcluded = string.Equals(db.Environment, "PROD", StringComparison.OrdinalIgnoreCase) &&
                (_config.ExcludedDatabases == null || !_config.ExcludedDatabases.Contains(db.Name, StringComparer.OrdinalIgnoreCase));

            if (isProdAndNotExcluded)
            {
                // Блокировка сессий: 0=открыты, 2=заблокированы (High severity)
                // Без throttling — блокировки в PROD критичны, отправляем мгновенно
                var sLockKey = $"1c.db.sessions_lock[{db.Name}]";
                var sLockVal = string.Equals(db.SessionsDeny, "on", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                metrics.Add((sLockKey, sLockVal));

                // Блокировка рег.заданий: 0=включены, 2=заблокированы (High severity)
                var jLockKey = $"1c.db.jobs_lock[{db.Name}]";
                var jLockVal = string.Equals(db.ScheduledJobsDeny, "on", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                metrics.Add((jLockKey, jLockVal));
            }
        }

        // ====== СЕРВЕРНЫЕ МЕТРИКИ: CPU/RAM/Disk/Uptime ======
        foreach (var m in ctx.ServerMetrics)
        {
            var server = m.Server;

            // Аптайм ОС
            if (m.UptimeSeconds > 0)
                metrics.Add(($"1c.server.uptime[{server}]", m.UptimeSeconds));

            // Процессор (CPU)
            var cpuCritVal = m.CriticalAlerts.Contains("CPU_Critical") ? 1 : 0;
            var cpuWarnVal = m.ActiveAlerts.Contains("CPU") ? 1 : 0;
            
            var cpuCritKey = $"1c.server.cpu.critical[{server}]";
            if (ShouldReportMetric(cpuCritKey, cpuCritVal, throttlingThreshold))
                metrics.Add((cpuCritKey, cpuCritVal));

            var cpuWarnKey = $"1c.server.cpu.warning[{server}]";
            if (ShouldReportMetric(cpuWarnKey, cpuWarnVal, throttlingThreshold))
                metrics.Add((cpuWarnKey, cpuWarnVal));

            // Оперативная память (RAM)
            var ramCritVal = m.CriticalAlerts.Contains("RAM_Critical") ? 1 : 0;
            var ramWarnVal = m.ActiveAlerts.Contains("RAM") ? 1 : 0;

            var ramCritKey = $"1c.server.ram.critical[{server}]";
            if (ShouldReportMetric(ramCritKey, ramCritVal, throttlingThreshold))
                metrics.Add((ramCritKey, ramCritVal));

            var ramWarnKey = $"1c.server.ram.warning[{server}]";
            if (ShouldReportMetric(ramWarnKey, ramWarnVal, throttlingThreshold))
                metrics.Add((ramWarnKey, ramWarnVal));

            // Диски: free + warning + critical
            foreach (var disk in m.Disks)
            {
                // Свободное место
                metrics.Add(($"system.disk.free[{server},{disk.Name}]", (double)disk.FreeGb));

                // Предупреждение по диску
                var diskWarnKey = $"1c.server.disk.warning[{server},{disk.Name}]";
                var diskWarnVal = m.ActiveAlerts.Contains($"Disk {disk.Name}") ? 1 : 0;
                if (ShouldReportMetric(diskWarnKey, diskWarnVal, throttlingThreshold))
                    metrics.Add((diskWarnKey, diskWarnVal));

                // Критическая ошибка по диску (ключ в CriticalAlerts: "Disk C:_Critical")
                var diskCritKey = $"1c.server.disk.critical[{server},{disk.Name}]";
                var diskCritVal = m.CriticalAlerts.Contains($"Disk {disk.Name}_Critical") ? 1 : 0;
                if (ShouldReportMetric(diskCritKey, diskCritVal, throttlingThreshold))
                    metrics.Add((diskCritKey, diskCritVal));
            }
        }

        // ====== СЕРВЕРНЫЕ МЕТРИКИ WORK RESOURCES (RemoteApp) ======
        var wrMachines = workResourcesService.GetCurrentState() ?? new List<WorkResourceMachineInfo>();
        foreach (var m in wrMachines)
        {
            var server = m.Server;

            // Аптайм ОС
            if (m.UptimeSeconds > 0)
                metrics.Add(($"1c.server.uptime[{server}]", m.UptimeSeconds));

            // Процессор (CPU)
            var cpuCritVal = m.CriticalAlerts.Contains("CPU_Critical") ? 1 : 0;
            var cpuWarnVal = m.ActiveAlerts.Contains("CPU") ? 1 : 0;

            var cpuCritKey = $"1c.server.cpu.critical[{server}]";
            if (ShouldReportMetric(cpuCritKey, cpuCritVal, throttlingThreshold))
                metrics.Add((cpuCritKey, cpuCritVal));

            var cpuWarnKey = $"1c.server.cpu.warning[{server}]";
            if (ShouldReportMetric(cpuWarnKey, cpuWarnVal, throttlingThreshold))
                metrics.Add((cpuWarnKey, cpuWarnVal));

            // Оперативная память (RAM)
            var ramCritVal = m.CriticalAlerts.Contains("RAM_Critical") ? 1 : 0;
            var ramWarnVal = m.ActiveAlerts.Contains("RAM") ? 1 : 0;

            var ramCritKey = $"1c.server.ram.critical[{server}]";
            if (ShouldReportMetric(ramCritKey, ramCritVal, throttlingThreshold))
                metrics.Add((ramCritKey, ramCritVal));

            var ramWarnKey = $"1c.server.ram.warning[{server}]";
            if (ShouldReportMetric(ramWarnKey, ramWarnVal, throttlingThreshold))
                metrics.Add((ramWarnKey, ramWarnVal));

            // Диски: free + warning + critical
            foreach (var disk in m.Disks)
            {
                metrics.Add(($"system.disk.free[{server},{disk.Name}]", (double)disk.FreeGb));

                var diskWarnKey = $"1c.server.disk.warning[{server},{disk.Name}]";
                var diskWarnVal = m.ActiveAlerts.Contains($"Disk {disk.Name}") ? 1 : 0;
                if (ShouldReportMetric(diskWarnKey, diskWarnVal, throttlingThreshold))
                    metrics.Add((diskWarnKey, diskWarnVal));

                var diskCritKey = $"1c.server.disk.critical[{server},{disk.Name}]";
                var diskCritVal = m.CriticalAlerts.Contains($"Disk {disk.Name}_Critical") ? 1 : 0;
                if (ShouldReportMetric(diskCritKey, diskCritVal, throttlingThreshold))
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

            // Добавляем метрику размера пакета ПЕРЕД созданием PacketInfo и JSON для фронтенда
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

            // Формируем JSON для фронтенда с читаемым форматированием
            _lastJson = JsonSerializer.Serialize(new {
                request = "sender data",
                data = metrics.Select(m => new { host = zabbixHost, key = m.Key, value = m.Value?.ToString() }).ToArray()
            }, _indentedJson);
            _lastPacket = packet;

            // Отправляем обновление на фронтенд в camelCase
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

    private bool ShouldReportMetric(string key, int currentStatus, int threshold)
    {
        if (!_statusCache.TryGetValue(key, out var cached))
        {
            _statusCache[key] = (currentStatus, 0);
            return true;
        }

        if (cached.Status == currentStatus)
        {
            // Статус стабилен, сбрасываем счетчик флаппинга
            if (cached.FlappingCount > 0)
                _statusCache[key] = (currentStatus, 0);
            return true;
        }

        // Статус изменился!
        var newCount = cached.FlappingCount + 1;
        if (newCount >= threshold)
        {
            // Порог дребезга превышен, подтверждаем новый статус
            _statusCache[key] = (currentStatus, 0);
            logger.LogInformation("Zabbix Throttling: статус для {key} изменился на {status} после {count} попыток.", key, currentStatus, newCount);
            return true;
        }

        // Подавляем отправку до подтверждения (стабилизации)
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
