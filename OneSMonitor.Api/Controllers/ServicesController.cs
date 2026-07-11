using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSMonitor.Api.Services;
using OneSMonitor.Core.Models;
using Microsoft.Extensions.Options;
using System.ServiceProcess;
using System.Management;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class ServicesController : ControllerBase
{
    private readonly ILogger<ServicesController> _logger;
    private readonly IAuditService _auditService;
    private readonly OneSMonitorConfig _config;
    private readonly ServiceRestartHistoryService _restartHistoryService;

    public ServicesController(ILogger<ServicesController> logger, IAuditService auditService, IOptions<OneSMonitorConfig> config, ServiceRestartHistoryService restartHistoryService)
    {
        _logger = logger;
        _auditService = auditService;
        _config = config.Value;
        _restartHistoryService = restartHistoryService;
    }

    [HttpPost("control")]
    public async Task<IActionResult> ControlService([FromBody] ServiceControlRequest request)
    {
        _logger.LogInformation("Запрос управления службой: {action} для {service} на {server}", request.Action, request.ServiceName, request.Server);

        // RBAC: проверка наличия действия canControlServices и доступа к серверу
        if (!AuthController.HasAction(User, "canControlServices"))
            return StatusCode(403, new { error = "Нет прав на управление службами (canControlServices)" });
        if (!AuthController.IsServerAllowed(User, request.Server))
            return StatusCode(403, new { error = $"Нет доступа к серверу {request.Server}" });

        // Проверка безопасности: разрешены только службы, связанные с 1С
        if (!IsServiceAllowed(request.ServiceName))
        {
            return BadRequest("Управление данной службой запрещено.");
        }

        try
        {
            // ManagementScope для подключения к WMI удалённого сервера
            var options = new ConnectionOptions();
            // В контексте Windows-аутентификации должно работать, если у пользователя есть права администратора на удалённом сервере
            var scope = new ManagementScope($@"\\{request.Server}\root\cimv2", options);
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            await Task.Run(() => scope.Connect()).WaitAsync(TimeSpan.FromSeconds(10));

            var query = new SelectQuery($"SELECT * FROM Win32_Service WHERE Name = '{request.ServiceName}'");
            using var searcher = new ManagementObjectSearcher(scope, query);
            var service = searcher.Get().Cast<ManagementObject>().FirstOrDefault();

            if (service == null)
            {
                return NotFound($"Service {request.ServiceName} not found on {request.Server}");
            }

            string resultStatus = "Success";
            object? errorCode = 0;

            switch (request.Action.ToLower())
            {
                case "start":
                    errorCode = service.InvokeMethod("StartService", null);
                    break;
                case "stop":
                    errorCode = service.InvokeMethod("StopService", null);
                    break;
                case "restart":
                    service.InvokeMethod("StopService", null);
                    // Ожидание остановки службы: код 10 возникает при попытке запуска в состоянии "Stopping"
                    for (int i = 0; i < 30; i++)
                    {
                        service.Get();
                        if (service["State"]?.ToString() == "Stopped")
                            break;
                        await Task.Delay(1000);
                    }
                    errorCode = service.InvokeMethod("StartService", null);
                    break;
                default:
                    return BadRequest("Некорректное действие. Используйте start, stop или restart.");
            }

            if (errorCode != null && (uint)errorCode != 0)
            {
                resultStatus = $"Error code: {errorCode}";
                _logger.LogWarning("Служба {action} завершилась с кодом ошибки {code}", request.Action, errorCode);
                _auditService.LogAction(User.Identity?.Name ?? "Unknown", $"Service{request.Action}", $"{request.ServiceName} ({request.Server})", resultStatus);
                
                _restartHistoryService.AddRecord(new ServiceRestartRecord(DateTime.UtcNow, request.ServiceName, request.Server, request.Action, User.Identity?.Name ?? "Unknown", resultStatus));

                return BadRequest($"Failed to {request.Action} service. Error code: {errorCode}");
            }

            _auditService.LogAction(User.Identity?.Name ?? "Unknown", $"Service{request.Action}", $"{request.ServiceName} ({request.Server})", "Успешно");
            _restartHistoryService.AddRecord(new ServiceRestartRecord(DateTime.UtcNow, request.ServiceName, request.Server, request.Action, User.Identity?.Name ?? "Unknown", "Success"));

            return Ok(new { message = $"Служба «{request.ServiceName}» успешно {request.Action switch { "start" => "запущена", "stop" => "остановлена", "restart" => "перезапущена", _ => request.Action }} на {request.Server}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка управления службой {service} на {server}", request.ServiceName, request.Server);
            _auditService.LogAction(User.Identity?.Name ?? "Unknown", $"Service{request.Action}", $"{request.ServiceName} ({request.Server})", $"Error: {ex.Message}");
            
            _restartHistoryService.AddRecord(new ServiceRestartRecord(DateTime.UtcNow, request.ServiceName, request.Server, request.Action, User.Identity?.Name ?? "Unknown", $"Error: {ex.Message}"));
            
            return StatusCode(500, ex.Message);
        }
    }

    [HttpGet("restart-history")]
    public IActionResult GetRestartHistory()
    {
        return Ok(_restartHistoryService.GetHistory());
    }

    private bool IsServiceAllowed(string serviceName)
    {
        // Разрешённые службы платформы 1С
        var allowed1c = new[] { "1C:Enterprise", "Agent 1C", "ras" }; // Основные службы 1С
        if (allowed1c.Any(p => serviceName.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
            serviceName.Contains("1C", StringComparison.OrdinalIgnoreCase))
            return true;

        // Службы серверов лицензирования из конфигурации (LicenceServiceNames)
        if (_config.LicenceServiceNames.Any(n => 
            serviceName.StartsWith(n, StringComparison.OrdinalIgnoreCase) ||
            serviceName.Equals(n, StringComparison.OrdinalIgnoreCase)))
            return true;

        // Служба самого мониторинга (OneSMonitor)
        if (!string.IsNullOrEmpty(_config.AppServiceName) && 
            serviceName.Equals(_config.AppServiceName, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }
}

public class ServiceControlRequest
{
    public string Server { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty; // запуск, остановка, перезапуск
}
