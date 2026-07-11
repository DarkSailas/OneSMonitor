using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class SettingsController : ControllerBase
{
    private readonly ISettingsService _settingsService;

    public SettingsController(ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    [HttpPost("zabbix-interval")]
    [Authorize(Roles = "Admin")]
    public IActionResult SetZabbixInterval([FromBody] ZabbixIntervalRequest request)
    {
        if (request.IntervalSeconds < 10 || request.IntervalSeconds > 600)
        {
            return BadRequest(new { message = "Interval must be between 10 and 600 seconds" });
        }

        _settingsService.SetDataCollectionInterval(request.IntervalSeconds);
        return Ok(new { message = "Interval updated successfully" });
    }

    [HttpGet("zabbix-interval")]
    public IActionResult GetZabbixInterval()
    {
        return Ok(new { intervalSeconds = _settingsService.GetDataCollectionInterval() });
    }
}

public class ZabbixIntervalRequest
{
    public int IntervalSeconds { get; set; }
}
