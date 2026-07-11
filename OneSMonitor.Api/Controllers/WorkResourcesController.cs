using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;

namespace OneSMonitor.Api.Controllers;

/// <summary>API для раздела Work Resources (RemoteApp/терминальные серверы).</summary>
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class WorkResourcesController : ControllerBase
{
    private readonly IWorkResourcesService _workResourcesService;
    private readonly ILogger<WorkResourcesController> _logger;

    public WorkResourcesController(
        IWorkResourcesService workResourcesService,
        ILogger<WorkResourcesController> logger)
    {
        _workResourcesService = workResourcesService;
        _logger = logger;
    }

    /// <summary>Получить текущее состояние всех RemoteApp серверов.</summary>
    [HttpGet]
    public IActionResult GetWorkResources()
    {
        // RBAC: только admin
        if (!AuthController.HasAction(User, "canViewWorkResources"))
            return StatusCode(403, new { error = "Нет прав на просмотр Work Resources" });

        var state = _workResourcesService.GetCurrentState();
        return Ok(state);
    }

    /// <summary>Принудительно запустить сбор данных.</summary>
    [HttpPost("collect")]
    public async Task<IActionResult> Collect()
    {
        if (!AuthController.HasAction(User, "canViewWorkResources"))
            return StatusCode(403, new { error = "Нет прав" });

        await _workResourcesService.CollectAsync(HttpContext.RequestAborted);
        return Ok(new { message = "Сбор данных запущен" });
    }

    /// <summary>Завершить процесс 1cv8/1cv8c по PID на указанном сервере.</summary>
    [HttpPost("terminate")]
    public async Task<IActionResult> TerminateProcess([FromBody] TerminateProcessRequest request)
    {
        if (!AuthController.HasAction(User, "canTerminateProcess"))
            return StatusCode(403, new { error = "Нет прав на завершение процессов" });

        if (string.IsNullOrWhiteSpace(request.Server) || request.Pid <= 0)
            return BadRequest(new { error = "server и pid обязательны" });

        var (success, message) = await _workResourcesService.TerminateProcessAsync(request.Server, request.Pid, HttpContext.RequestAborted);
        return success ? Ok(new { message }) : BadRequest(new { error = message });
    }

    /// <summary>Завершить сеанс пользователя на указанном сервере (все процессы 1С пользователя).</summary>
    [HttpPost("terminate-session")]
    public async Task<IActionResult> TerminateUserSession([FromBody] TerminateSessionRequest request)
    {
        if (!AuthController.HasAction(User, "canTerminateProcess"))
            return StatusCode(403, new { error = "Нет прав на завершение процессов" });

        if (string.IsNullOrWhiteSpace(request.Server) || string.IsNullOrWhiteSpace(request.UserName))
            return BadRequest(new { error = "server и userName обязательны" });

        var (success, message, count) = await _workResourcesService.TerminateUserSessionAsync(request.Server, request.UserName, HttpContext.RequestAborted);
        return success ? Ok(new { message, terminatedCount = count }) : BadRequest(new { error = message });
    }
}

public class TerminateProcessRequest
{
    public string Server { get; set; } = string.Empty;
    public int Pid { get; set; }
}

public class TerminateSessionRequest
{
    public string Server { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
}