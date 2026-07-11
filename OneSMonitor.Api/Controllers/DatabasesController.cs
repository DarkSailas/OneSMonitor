using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OneSMonitor.Api.Services;
using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class DatabasesController(
    ILogger<DatabasesController> logger,
    IOptions<OneSMonitorConfig> config,
    IAuditService auditService,
    IClusterDataProvider clusterProvider,
    IInfobaseCacheManager ibCache,
    IMemoryCache memCache) : ControllerBase
{
    private readonly OneSMonitorConfig _config = config.Value;

    [HttpPost("update-lock")]
    public async Task<IActionResult> UpdateLock([FromBody] UpdateLockRequest request)
    {
        logger.LogWarning("[1c-maintenance] Запрос на изменение блокировки: {type}={value} для {db} на {server}", request.LockType, request.Value, request.DatabaseName, request.Server);

        var requestHost = request.Server.Split(':')[0];
        var cluster = _config.Clusters.FirstOrDefault(c => 
            c.HostName.Equals(requestHost, StringComparison.OrdinalIgnoreCase) ||
            c.Server.Equals(request.Server, StringComparison.OrdinalIgnoreCase));

        if (cluster == null)
        {
            logger.LogError("[1c-maintenance] Кластер НЕ НАЙДЕН для {server}", request.Server);
            return NotFound(new { error = "Кластер не найден для " + request.Server });
        }

        var racPath = _config.RacPath;
        if (string.IsNullOrEmpty(racPath)) return BadRequest(new { error = "Путь к rac.exe не настроен" });

        try
        {
            var ras = cluster.RasAddress;
            var clusterListOutput = await clusterProvider.RunSmartRacAsync(cluster, racPath, "cluster", "list");
            if (string.IsNullOrWhiteSpace(clusterListOutput))
                return BadRequest(new { error = "Не удалось получить список кластеров или кластер недоступен" });

            var clusters = RacParser.ParseClusters(clusterListOutput);
            foreach (var cid in clusters.Keys)
            {
                var ibListOutput = await clusterProvider.RunSmartRacAsync(cluster, racPath, "infobase", "summary list", cid);
                if (string.IsNullOrWhiteSpace(ibListOutput)) continue;

                var infoBases = RacParser.ParseInfoBases(ibListOutput);
                var targetIb = infoBases.FirstOrDefault(ib => ib.Name.Equals(request.DatabaseName, StringComparison.OrdinalIgnoreCase));

                if (targetIb.Id != null)
                {
                    var ibId = targetIb.Id;
                    var valParam = request.Value ? "on" : "off";
                    var action = request.LockType switch
                    {
                        "sessions" => $"update --infobase={ibId} --sessions-deny={valParam}" + (valParam == "on" ? " --permission-code=1230" : ""), // permission-code для принудительного завершения сессий
                        "jobs" => $"update --infobase={ibId} --scheduled-jobs-deny={valParam}",
                        _ => null
                    };

                    if (action != null)
                    {
                        var result = await clusterProvider.RunSmartRacAsync(cluster, racPath, "infobase", action, cid);
                        if (!string.IsNullOrWhiteSpace(result))
                        {
                            if (request.LockType == "sessions") ibCache.Update(ibId, valParam, null);
                            else if (request.LockType == "jobs") ibCache.Update(ibId, null, valParam);

                            memCache.Remove($"ib_list_{ras}_{cid}");
                            memCache.Remove($"cluster_list_{ras}");
                            
                            auditService.LogAction(User.Identity?.Name ?? "Unknown", $"UpdateLock:{request.LockType}", $"{request.DatabaseName} ({request.Server})", valParam);
                            return Ok(new { message = $"Блокировка {request.LockType} изменена на {request.Value}" });
                        }
                    }
                }
            }

            return BadRequest(new { error = "Информационная база не найдена в кластере" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Ошибка при изменении блокировки для {db}", request.DatabaseName);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}

public class UpdateLockRequest
{
    public string Server { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = string.Empty;
    public string LockType { get; set; } = string.Empty; // "sessions" — блокировка сессий, "jobs" — блокировка регламентных заданий
    public bool Value { get; set; }
}
