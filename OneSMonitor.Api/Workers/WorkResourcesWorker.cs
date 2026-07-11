using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OneSMonitor.Api.Hubs;
using OneSMonitor.Api.Services;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Workers;

/// <summary>Фоновый сбор данных для раздела Work Resources (RemoteApp/терминальные серверы).</summary>
public class WorkResourcesWorker : BackgroundService
{
    private readonly ILogger<WorkResourcesWorker> _logger;
    private readonly IWorkResourcesService _workResourcesService;
    private readonly IHubContext<MonitoringHub> _hubContext;
    private readonly IStateService _stateService;
    private readonly OneSMonitorConfig _config;

    public WorkResourcesWorker(
        ILogger<WorkResourcesWorker> logger,
        IWorkResourcesService workResourcesService,
        IHubContext<MonitoringHub> hubContext,
        IStateService stateService,
        IOptions<OneSMonitorConfig> config)
    {
        _logger = logger;
        _workResourcesService = workResourcesService;
        _hubContext = hubContext;
        _stateService = stateService;
        _config = config.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(
            _config.WorkResources?.CollectionIntervalSeconds > 0
                ? _config.WorkResources.CollectionIntervalSeconds
                : 900);

        _logger.LogInformation("WorkResourcesWorker запущен, интервал сбора: {interval}s", interval.TotalSeconds);

        // Первый сбор сразу после старта
        await CollectAndBroadcastAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
                await CollectAndBroadcastAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "WorkResourcesWorker: ошибка в цикле сбора");
            }
        }
    }

    private async Task CollectAndBroadcastAsync(CancellationToken ct)
    {
        try
        {
            await _workResourcesService.CollectAsync(ct);
            var state = _workResourcesService.GetCurrentState();

            // Отправляем отдельное обновление для вкладки Work Resources
            await _hubContext.Clients.All.SendAsync("UpdateWorkResources", state, ct);

            // Также отправляем алерты Work Resources через UpdateFullStatus,
            // чтобы они отображались на главной странице в ленте проблем
            var lastStatus = _stateService.GetLastStatus();
            Dictionary<string, object?> payload;
            if (lastStatus is Dictionary<string, object?> dict)
            {
                payload = new Dictionary<string, object?>(dict)
                {
                    ["WorkResources"] = state
                };
            }
            else
            {
                payload = new Dictionary<string, object?>
                {
                    ["WorkResources"] = state
                };
            }
            _stateService.SetLastStatus(payload);
            await _hubContext.Clients.All.SendAsync("UpdateFullStatus", payload, ct);

            _logger.LogDebug("WorkResources: отправлено {count} серверов", state.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WorkResourcesWorker: ошибка сбора/отправки");
        }
    }
}