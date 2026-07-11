using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class AuditController(IAuditService auditService) : ControllerBase
{
    [HttpGet("logs")]
    public IActionResult GetLogs([FromQuery] int count = 500)
    {
        var entries = auditService.GetLatestEntries(count);
        return Ok(entries.OrderByDescending(e => e.Timestamp));
    }
}
