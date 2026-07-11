using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class TerminalController(ITerminalService terminalService, IAuditService auditService) : ControllerBase
{
    private bool IsAdmin => User.FindFirst("IsAdmin")?.Value == "True";

    [HttpPost("execute")]
    public async Task<IActionResult> Execute([FromBody] ExecuteRequest request, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        
        var user = User.Identity?.Name ?? "anonymous";
        auditService.LogAction(user, "TERMINAL_EXECUTE", $"{request.Shell}: {request.Command}");
        
        var result = await terminalService.ExecuteCommandAsync(request.Command, request.Shell, ct);
        return Ok(new { output = result });
    }

    [HttpGet("scripts")]
    public async Task<IActionResult> GetScripts()
    {
        if (!IsAdmin) return Forbid();
        return Ok(await terminalService.GetScriptsAsync());
    }

    [HttpPost("scripts")]
    public async Task<IActionResult> SaveScript([FromBody] SavedScript script)
    {
        if (!IsAdmin) return Forbid();
        await terminalService.SaveScriptAsync(script);
        return Ok();
    }

    [HttpDelete("scripts/{name}")]
    public async Task<IActionResult> DeleteScript(string name)
    {
        if (!IsAdmin) return Forbid();
        await terminalService.DeleteScriptAsync(name);
        return Ok();
    }
}

public record ExecuteRequest(string Command, string Shell);
