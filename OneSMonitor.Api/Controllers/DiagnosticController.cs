using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class DiagnosticController : ControllerBase
{
    private readonly OneSMonitorConfig _config;

    public DiagnosticController(IOptions<OneSMonitorConfig> config)
    {
        _config = config.Value;
    }

    /// <summary>
    /// Возвращает текущую конфигурацию мониторинга (для диагностики)
    /// </summary>
    [HttpGet]
    public IActionResult GetDiagnostics()
    {
        return Ok(new
        {
            racPath = _config.RacPath,
            racExists = System.IO.File.Exists(_config.RacPath),
            dataCollectionIntervalSeconds = _config.DataCollectionIntervalSeconds,
            clustersCount = _config.Clusters.Count,
            clusters = _config.Clusters.Select(c => new
            {
                server = c.Server,
                host = c.Server.Split(':')[0],
                rasAddress = c.RasAddress
            }).ToList(),
            zabbix = new
            {
                server = _config.Zabbix.Server,
                port = _config.Zabbix.Port,
                hostName = _config.Zabbix.DefaultHostName
            }
        });
    }
}
