using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;
using System.Management;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class ProcessesController : ControllerBase
{
    private readonly ILogger<ProcessesController> _logger;
    private readonly IAuditService _auditService;

    public ProcessesController(ILogger<ProcessesController> logger, IAuditService auditService)
    {
        _logger = logger;
        _auditService = auditService;
    }

    [HttpDelete("{server}/{pid}")]
    public async Task<IActionResult> KillProcess(string server, int pid)
    {
        _logger.LogInformation("Запрос на завершение процесса PID {pid} на {server}", pid, server);

        // RBAC: проверка наличия действия canKillProcesses и доступа к серверу
        if (!AuthController.HasAction(User, "canKillProcesses"))
            return StatusCode(403, new { error = "Нет прав на завершение процессов (canKillProcesses)" });
        if (!AuthController.IsServerAllowed(User, server))
            return StatusCode(403, new { error = $"Нет доступа к серверу {server}" });

        if (pid <= 0)
        {
            return BadRequest("Некорректный PID.");
        }

        try
        {
            var options = new ConnectionOptions();
            var scope = new ManagementScope($@"\\{server}\root\cimv2", options);
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            await Task.Run(() => scope.Connect()).WaitAsync(TimeSpan.FromSeconds(10));

            // Проверяем существование процесса на удалённом сервере
            var query = new SelectQuery($"SELECT * FROM Win32_Process WHERE ProcessId = {pid}");
            using var searcher = new ManagementObjectSearcher(scope, query);
            var process = searcher.Get().Cast<ManagementObject>().FirstOrDefault();

            if (process == null)
            {
                return NotFound($"Process with PID {pid} not found on {server}");
            }

            // Дополнительная проверка: процесс должен относиться к платформе 1С
            var processName = process["Name"]?.ToString() ?? "";
            var allowedNames = new[] { "rphost.exe", "rmngr.exe", "ragent.exe", "ras.exe" };
            
            if (!allowedNames.Any(n => processName.Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                return BadRequest($"Завершение процесса '{processName}' запрещено.");
            }

            var errorCode = process.InvokeMethod("Terminate", new object[] { 0 });

            if (errorCode != null && (uint)errorCode != 0)
            {
                _logger.LogWarning("Не удалось завершить процесс {pid} ({name}), код ошибки {code}", pid, processName, errorCode);
                _auditService.LogAction(User.Identity?.Name ?? "Unknown", "ProcessTerminate", $"{processName} ({pid}) on {server}", $"Error: {errorCode}");
                return BadRequest($"Failed to terminate process. Error code: {errorCode}");
            }

            _logger.LogInformation("Успешно завершён процесс {pid} ({name}) на {server}", pid, processName, server);
            _auditService.LogAction(User.Identity?.Name ?? "Unknown", "ProcessTerminate", $"{processName} ({pid}) on {server}", "Success");
            
            return Ok(new { message = $"Процесс {processName} (PID {pid}) завершен." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка завершения процесса {pid} на {server}", pid, server);
            _auditService.LogAction(User.Identity?.Name ?? "Unknown", "ProcessTerminate", $"PID {pid} on {server}", $"Error: {ex.Message}");
            return StatusCode(500, ex.Message);
        }
    }
}
