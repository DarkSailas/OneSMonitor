using System.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OneSMonitor.Api.Hubs;
using OneSMonitor.Api.Services;
using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;

namespace OneSMonitor.Api.Workers;

public class MonitoringWorker(
    ILogger<MonitoringWorker> logger,
    IOptions<OneSMonitorConfig> config,
    IHubContext<MonitoringHub> hubContext,
    ISettingsService settingsService,
    IStateService stateService,
    IClusterDataProvider clusterProvider,
    ISystemDataProvider systemProvider,
    IResourceAlertService alertService,
    IConfiguration configuration,
    IHealthTimelineService healthTimeline,
    IDbAccessibilityService dbAccessibility,
    IZabbixReportService zabbixReport,
    IWorkResourcesService workResourcesService
    ) : BackgroundService
{
    private readonly OneSMonitorConfig _config = config.Value;
    private readonly IConfiguration _configuration = configuration;
    private readonly ConcurrentDictionary<string, List<InfoBaseStatus>> _clusterDbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ServiceStatus>> _serverServiceCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ServerMetrics> _serverMetricsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _clusterErrorState = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _clusterSemaphore = new(12);

    // Кастомные метрики цикла мониторинга (A-6)
    private static readonly Meter _meter = new("OneSMonitor.MonitoringWorker", "1.0.0");
    private static readonly Histogram<double> _cycleDurationMs = _meter.CreateHistogram<double>(
        "monitoring.cycle.duration.ms", unit: "ms", description: "Duration of monitoring cycle");
    private static readonly Counter<long> _cycleTotal = _meter.CreateCounter<long>(
        "monitoring.cycle.total", description: "Total monitoring cycles completed");
    private static readonly Gauge<int> _cycleDatabasesGauge = _meter.CreateGauge<int>(
        "monitoring.databases.count", description: "Number of databases in last cycle");
    private static readonly Gauge<int> _cycleServicesGauge = _meter.CreateGauge<int>(
        "monitoring.services.count", description: "Number of services in last cycle");
    private static readonly Gauge<int> _cycleSessionsGauge = _meter.CreateGauge<int>(
        "monitoring.sessions.count", description: "Number of sessions in last cycle");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        settingsService.SetDataCollectionInterval(_config.DataCollectionIntervalSeconds <= 0 ? 60 : _config.DataCollectionIntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            try { await RunMonitoringCycle(stoppingToken); }
            catch (Exception ex) { logger.LogError(ex, "Ошибка цикла"); }
            
            var targetDelay = TimeSpan.FromSeconds(settingsService.GetDataCollectionInterval());
            var actualDelay = targetDelay - sw.Elapsed;
            if (actualDelay > TimeSpan.Zero)
            {
                await Task.Delay(actualDelay, stoppingToken);
            }
        }
    }

    private async Task RunMonitoringCycle(CancellationToken ct)
    {
        var alertConfig = _configuration.GetSection("ZabbixMetrics").Get<ZabbixMetricsConfig>()
                          ?? _configuration.GetSection("Monitoring:ZabbixMetrics").Get<ZabbixMetricsConfig>()
                          ?? new();

        var sw = Stopwatch.StartNew();
        var allDbs = new ConcurrentBag<InfoBaseStatus>();
        var allSvcs = new ConcurrentBag<ServiceStatus>();
        var allProcs = new ConcurrentBag<WorkerProcessInfo>();
        var allSess = new ConcurrentBag<SessionDetail>();
        var allLocks = new ConcurrentBag<LockInfo>();
        var allMetrics = new ConcurrentBag<ServerMetrics>();
        var rasServices = new ConcurrentBag<RasServiceInfo>();
        var clusterStatus = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var processedHosts = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        await Task.WhenAll(_config.Clusters.Select(async cluster =>
        {
            await _clusterSemaphore.WaitAsync(ct);
            try
            {
                var host = cluster.HostName;
                bool needHostData = processedHosts.TryAdd(host, 0);

                var hostTask = needHostData ? Task.Run(async () => {
                    var svcs = await systemProvider.GetServiceStatusesAsync(host, cluster.Environment, ct);
                    if (svcs.Any()) {
                        // Исключаем RAS из основного списка (они идут в rasServices)
                        foreach (var s in svcs.Where(s => !s.ServiceName.Contains("ras", StringComparison.OrdinalIgnoreCase) && 
                                                        !s.DisplayName.Contains("ras", StringComparison.OrdinalIgnoreCase))) 
                            allSvcs.Add(s); 
                        _serverServiceCache[host] = svcs; 
                    }
                    else if (_serverServiceCache.TryGetValue(host, out var cached)) { 
                        foreach (var s in cached.Where(s => !s.ServiceName.Contains("ras", StringComparison.OrdinalIgnoreCase) && 
                                                           !s.DisplayName.Contains("ras", StringComparison.OrdinalIgnoreCase))) 
                            allSvcs.Add(s); 
                        _clusterErrorState[host] = 1; 
                    }

                    var metrics = await systemProvider.GetServerMetricsAsync(host, ct);
                    if (metrics.TotalRamMb > 0) { allMetrics.Add(metrics); _serverMetricsCache[host] = metrics; }
                    else if (_serverMetricsCache.TryGetValue(host, out var cached)) { allMetrics.Add(cached); _clusterErrorState[host] = 1; }
                }) : Task.CompletedTask;

                var res = await clusterProvider.GetClusterDataAsync(cluster, _config.RacPath ?? "rac.exe", ct);
                clusterStatus[cluster.RasAddress] = res.ClusterAvailable ? 1 : 0;
                
                await hostTask;

                // Сбор статуса самой службы RAS после того, как hostTask завершился и allSvcs заполнился
                var rasHost = cluster.HostName;
                var rasPort = cluster.RasPort;
                // Легкий поиск RAS: только по службам текущего хоста (исходный список из кэша или свежий)
                if (!_serverServiceCache.TryGetValue(rasHost, out var hostSvcs)) hostSvcs = new List<ServiceStatus>();
                
                var rasSvc = hostSvcs.FirstOrDefault(s => s.ServiceName.Contains(rasPort.ToString()) || 
                                                          s.DisplayName.Contains(rasPort.ToString()) ||
                                                          (s.ServiceName.Contains("ras", StringComparison.OrdinalIgnoreCase) && 
                                                           hostSvcs.Count(x => x.ServiceName.Contains("ras", StringComparison.OrdinalIgnoreCase)) == 1));

                
                rasServices.Add(new RasServiceInfo {
                    Server = rasHost,
                    Port = rasPort,
                    ClusterName = cluster.Server, // Используем строку подключения как идентификатор кластера
                    State = rasSvc?.State ?? "Unknown",
                    Status = (rasSvc?.Status == 1 && res.ClusterAvailable) ? 1 : 0,
                    Message = res.ClusterAvailable ? null : (res.ErrorMessage ?? "Cluster logical connection failed"),
                    Pid = rasSvc?.Pid,
                    Environment = cluster.Environment
                });

                if (res.ClusterAvailable)
                {
                    // Фильтруем исключённые из мониторинга базы
                    var filteredDbs = _config.ExcludedDatabases?.Count > 0
                        ? res.Databases.Where(d => !_config.ExcludedDatabases.Contains(d.Name, StringComparer.OrdinalIgnoreCase)).ToList()
                        : res.Databases;
                    foreach (var d in filteredDbs) allDbs.Add(d);
                    foreach (var p in res.Processes) allProcs.Add(p);
                    foreach (var s in res.Sessions) allSess.Add(s);
                    foreach (var l in res.Locks) allLocks.Add(l);
                    _clusterDbCache[cluster.RasAddress] = filteredDbs;
                }
                else if (_clusterDbCache.TryGetValue(cluster.RasAddress, out var cached))
                {
                    foreach (var d in cached) allDbs.Add(d);
                    _clusterErrorState[host] = 1;
                }
            }
            finally { _clusterSemaphore.Release(); }
        }));

        await Task.WhenAll(_config.LicenceServers.Select(async host =>
        {
            await _clusterSemaphore.WaitAsync(ct);
            try
            {
                bool isNewHost = processedHosts.TryAdd(host, 0);

                // Всегда получаем лицензионные службы (licenceOnly=true), даже если хост уже обработан как кластер.
                // При обработке кластера службы получаются без фильтра лицензий, поэтому лицензионные службы
                // могут быть не найдены. Этот запрос гарантирует, что все лицензионные службы будут обнаружены.
                var svcs = await systemProvider.GetServiceStatusesAsync(host, "ALL", ct, licenceOnly: true);
                if (svcs.Any()) { foreach (var s in svcs) allSvcs.Add(s); _serverServiceCache[host] = svcs; }
                else if (_serverServiceCache.TryGetValue(host, out var cached)) { foreach (var s in cached) allSvcs.Add(s); _clusterErrorState[host] = 1; }

                // Метрики сервера получаем только если хост ещё не был обработан (чтобы избежать дублирования)
                if (isNewHost)
                {
                    var metrics = await systemProvider.GetServerMetricsAsync(host, ct);
                    if (metrics.TotalRamMb > 0) { allMetrics.Add(metrics); _serverMetricsCache[host] = metrics; }
                    else if (_serverMetricsCache.TryGetValue(host, out var cachedM)) { allMetrics.Add(cachedM); _clusterErrorState[host] = 1; }
                }
            }
            finally { _clusterSemaphore.Release(); }
        }));

        await Task.WhenAll(_config.MonitoredServers.Select(async host =>
        {
            await _clusterSemaphore.WaitAsync(ct);
            try
            {
                bool needHostData = processedHosts.TryAdd(host, 0);
                if (!needHostData) return;

                var svcs = await systemProvider.GetServiceStatusesAsync(host, "ALL", ct);
                if (svcs.Any()) { foreach (var s in svcs) allSvcs.Add(s); _serverServiceCache[host] = svcs; }
                else if (_serverServiceCache.TryGetValue(host, out var cached)) { foreach (var s in cached) allSvcs.Add(s); _clusterErrorState[host] = 1; }

                var metrics = await systemProvider.GetServerMetricsAsync(host, ct);
                if (metrics.TotalRamMb > 0) { allMetrics.Add(metrics); _serverMetricsCache[host] = metrics; }
                else if (_serverMetricsCache.TryGetValue(host, out var cachedM)) { allMetrics.Add(cachedM); _clusterErrorState[host] = 1; }
            }
            finally { _clusterSemaphore.Release(); }
        }));

        // === Backend Stability: Snapshot Merge & Alerts ===
        // Если какой-то хост/кластер не ответил, мы берем его данные из кэша, 
        // но только если в текущем цикле этот хост помечен как проблемный.
        
        var finalDbs = allDbs.ToList();
        var finalSvcs = allSvcs.ToList();
        var finalMetrics = allMetrics.ToList();

        // === O(1) merge: строим HashSet сразу, без Any() в цикле ===
        var existingDbKeys  = new HashSet<(string, string)>(finalDbs.Select(d => (d.Server, d.Name)),     EqualityComparer<(string,string)>.Default);
        var existingSvcKeys = new HashSet<(string, string)>(finalSvcs.Select(s => (s.Server, s.ServiceName)), EqualityComparer<(string,string)>.Default);

        foreach (var entry in _clusterErrorState)
        {
            if (entry.Value <= 0) continue;
            var host = entry.Key;

            foreach (var cachedList in _clusterDbCache.Values)
            {
                foreach (var d in cachedList.Where(d => d.Server == host && existingDbKeys.Add((d.Server, d.Name))))
                    finalDbs.Add(d);
            }
            if (_serverServiceCache.TryGetValue(host, out var cachedSvcs))
            {
                foreach (var s in cachedSvcs.Where(s => existingSvcKeys.Add((s.Server, s.ServiceName))))
                    finalSvcs.Add(s);
            }
            if (_serverMetricsCache.TryGetValue(host, out var cachedM) && !finalMetrics.Any(fm => fm.Server == host))
                finalMetrics.Add(cachedM);
        }

        // РАСЧЕТ АЛЕРТОВ И ПРОВЕРКА ДОСТУПНОСТИ БД
        var accessibilityTasks = finalDbs.Select(db => dbAccessibility.CheckAccessibilityAsync(db, ct));
        await Task.WhenAll(accessibilityTasks);

        foreach (var m in finalMetrics)
        {
            alertService.ProcessMetrics(m, alertConfig);
        }

        var sessList  = allSess.ToList();
        var procsList = allProcs.ToList();
        var locksList = allLocks.ToList();

        var licenses = sessList
            .Where(s => !string.IsNullOrEmpty(s.AppId) && s.AppId != "BackgroundJob")
            .GroupBy(s => s.AppId)
            .Select(g => new { AppId = g.Key, Count = g.Count(), Environment = g.First().Environment })
            .ToList();

        // === Health Score для Timeline ===
        int errorDbsCount  = finalDbs.Count(d => d.Status == 0);
        int errorSvcsCount = finalSvcs.Count(s => s.Status == 0);
        int critAlerts     = finalMetrics.Sum(m => (m.CriticalAlerts?.Count ?? 0));
        int healthScore    = 100;
        if (finalDbs.Count > 0)    healthScore -= (int)((double)errorDbsCount  / finalDbs.Count  * 40);
        if (finalSvcs.Count > 0)   healthScore -= (int)((double)errorSvcsCount / finalSvcs.Count * 30);
        if (critAlerts > 0)        healthScore -= Math.Min(critAlerts * 10, 50);
        healthScore = Math.Max(0, Math.Min(100, healthScore));
        int totalAlerts    = errorDbsCount + errorSvcsCount + critAlerts;
        healthTimeline.Record(healthScore, totalAlerts);

        var payload = new Dictionary<string, object?>
        {
            ["Databases"] = finalDbs,
            ["Services"] = finalSvcs,
            ["Processes"] = procsList,
            ["Sessions"] = sessList,
            ["Locks"] = locksList,
            ["Licenses"] = licenses,
            ["ServerMetrics"] = finalMetrics,
            ["ClusterStatus"] = clusterStatus.ToDictionary(),
            ["ZabbixConfig"] = alertConfig,
            ["RasServices"] = rasServices.ToList(),
            ["AppService"] = await GetAppServiceData(ct),
            ["ZabbixStatus"] = zabbixReport.GetStatusPayload(),
            ["ExcludedDatabases"] = _config.ExcludedDatabases,
            ["LicenceServers"] = _config.LicenceServers,
            ["HealthHistory"] = healthTimeline.GetHistory()
                .Select(h => new { t = h.Timestamp, score = h.Score, alerts = h.TotalAlerts }),
            ["WorkResources"] = workResourcesService.GetCurrentState()
        };

        stateService.SetLastStatus(payload);
        await hubContext.Clients.All.SendAsync("UpdateFullStatus", payload, ct);

        // Отправка в Zabbix вынесена в фоновый Task — не блокирует следующий цикл при таймаутах
        var cycleDuration = sw.Elapsed.TotalSeconds;
        var clusterErrorSnapshot = new ConcurrentDictionary<string, int>(_clusterErrorState);
        _clusterErrorState.Clear();

        _ = Task.Run(async () =>
        {
            try
            {
                await zabbixReport.ReportAsync(new MonitoringReportContext(
                    finalDbs, finalSvcs, procsList, sessList, locksList,
                    finalMetrics, clusterStatus.ToDictionary(), clusterErrorSnapshot, cycleDuration), ct);
            }
            catch (Exception ex) { logger.LogWarning(ex, "Ошибка отправки в Zabbix"); }
        }, ct);
        // A-6: Запись метрик цикла
        _cycleDurationMs.Record(sw.ElapsedMilliseconds);
        _cycleTotal.Add(1);
        _cycleDatabasesGauge.Record(finalDbs.Count);
        _cycleServicesGauge.Record(finalSvcs.Count);
        _cycleSessionsGauge.Record(sessList.Count);

        logger.LogDebug("Цикл мониторинга завершен за {ms}мс", sw.ElapsedMilliseconds);
    }

    private async Task<AppServiceInfo?> GetAppServiceData(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_config.AppServiceHost) || string.IsNullOrEmpty(_config.AppServiceName))
            return null;

        try
        {
            var svcs = await systemProvider.GetServiceStatusesAsync(_config.AppServiceHost, "SYSTEM", ct);
            var svc = svcs.FirstOrDefault(s => s.ServiceName.Equals(_config.AppServiceName, StringComparison.OrdinalIgnoreCase));
            if (svc != null)
            {
                return new AppServiceInfo
                {
                    Server = svc.Server,
                    ServiceName = svc.ServiceName,
                    DisplayName = svc.DisplayName,
                    Status = svc.Status,
                    State = svc.State,
                    Pid = svc.Pid,
                    Environment = svc.Environment,
                    PathName = svc.PathName
                };
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ошибка получения статуса службы OneSMonitor");
        }
        return null;
    }
}
