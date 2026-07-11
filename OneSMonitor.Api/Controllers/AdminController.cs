using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class AdminController : ControllerBase
{
    private readonly ILogService _logService;

    public AdminController(ILogService logService)
    {
        _logService = logService;
    }

    [HttpGet("logs")]
    public IActionResult GetLogs([FromQuery] int count = 100)
    {
        return Ok(_logService.GetLatestLogs(count));
    }


    [HttpPost("logs/clear")]
    public IActionResult ClearLogs()
    {
        _logService.Clear();
        return Ok(new { message = "Логи успешно очищены" });
    }
}
