using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;
using OneSMonitor.Api.Services;
using OneSMonitor.Core.Helpers;
using System.Diagnostics;
using Microsoft.AspNetCore.Antiforgery;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class SessionsController : ControllerBase
{
    private readonly OneSMonitorConfig _config;
    private readonly ILogger<SessionsController> _logger;
    private readonly IRacService _racService;
    private readonly IAuditService _auditService;

    public SessionsController(IOptions<OneSMonitorConfig> config, ILogger<SessionsController> logger, IRacService racService, IAuditService auditService)
    {
        _config = config.Value;
        _logger = logger;
        _racService = racService;
        _auditService = auditService;
    }

    [HttpDelete("{server}/{infobaseId}/{sessionId}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TerminateSession(string server, string infobaseId, string sessionId)
    {
        _logger.LogInformation("Запрос на завершение сессии: Сервер={server}, ИБ={ib}, Сессия={sess}", server, infobaseId, sessionId);

        // RBAC: проверка наличия действия canTerminateSessions и доступа к серверу
        if (!AuthController.HasAction(User, "canTerminateSessions"))
            return StatusCode(403, new { error = "Нет прав на завершение сессий (canTerminateSessions)" });
        if (!AuthController.IsServerAllowed(User, server.Split(':')[0]))
            return StatusCode(403, new { error = $"Нет доступа к серверу {server}" });

        // Поиск кластера: сначала точное совпадение Server (с портом), затем по HostName
        var cluster = _config.Clusters.FirstOrDefault(c => 
            c.Server.Equals(server, StringComparison.OrdinalIgnoreCase) || 
            c.HostName.Equals(server.Split(':')[0], StringComparison.OrdinalIgnoreCase));

        if (cluster == null)
        {
            _logger.LogWarning("Cluster not found for server: {server}", server);
            return NotFound(new { error = $"Кластер не найден для {server} в конфигурации" });
        }

        var racPath = _config.RacPath;
        if (string.IsNullOrEmpty(racPath))
        {
             _logger.LogError("Путь к rac.exe не настроен");
             return BadRequest(new { error = "Путь к rac.exe не настроен" });
        }

        try
        {
            var ras = cluster.RasAddress;
            var admin = cluster.ClusterUser;
            var pwd = cluster.ClusterPassword;
            var decryptedPwd = EncryptionHelper.Decrypt(pwd ?? "");

            async Task<RacResult> RunSmartRac(string mode, string action, string? clusterId = null, string? extraArgs = null)
            {
                var patterns = new List<Func<string, string, string, string, string, string>>();
                
                patterns.Add((r, m, a, c, u) => $"{r} {m} {a} {c} {u}");
                patterns.Add((r, m, a, c, u) => $"{r} {m} {a} {c.Replace("=", " ")} {u.Replace("=", " ")}");
                patterns.Add((r, m, a, c, u) => $"{m} {a} {r} {c} {u}");
                patterns.Add((r, m, a, c, u) => $"{m} {a} {r} {c.Replace("=", " ")} {u.Replace("=", " ")}");
                patterns.Add((r, m, a, c, u) => $"{r} {m} {c} {u} {a}");

                var authModes = new List<string> { "Anon", "InfobaseOnly", "Auth" };

                // Сначала пробуем предпочтительный шаблон командной строки
                int? prefIdx = _racService.GetPreferredPattern(ras);
                if (prefIdx.HasValue && prefIdx.Value < patterns.Count)
                {
                    foreach (var authMode in authModes)
                    {
                        if (authMode != "Anon" && string.IsNullOrEmpty(admin)) continue;
                        var res = await TryPattern(prefIdx.Value, authMode, false);
                        if (res != null) return res;
                    }
                }

                for (int i = 0; i < patterns.Count; i++)
                {
                    if (prefIdx.HasValue && i == prefIdx.Value) continue;

                    foreach (var authMode in authModes)
                    {
                        if (authMode != "Anon" && string.IsNullOrEmpty(admin)) continue;
                        var res = await TryPattern(i, authMode, true);
                        if (res != null) return res;
                    }
                }

                return new RacResult("", "Команда не выполнена ни с одним из шаблонов", -1);

                async Task<RacResult?> TryPattern(int patternIdx, string authMode, bool updatePreferred)
                {
                    var quotingVariations = new List<bool> { false, true }; // Варианты: без кавычек и с кавычками
                    foreach (var forceQuotes in quotingVariations)
                    {
                        string uParam = admin ?? "";
                        string pParam = decryptedPwd ?? "";
                        if (forceQuotes) { uParam = $"\"{uParam.Replace("\"", "\\\"")}\""; pParam = $"\"{pParam.Replace("\"", "\\\"")}\""; } // Экранирование кавычек
                        else { uParam = _racService.EscapeRacParam(uParam); pParam = _racService.EscapeRacParam(pParam); }

                        var cidVal = clusterId != null ? _racService.EscapeRacParam(clusterId) : ""; // Экранирование ID кластера
                        var cidPart = clusterId != null ? $"--cluster={cidVal}" : "";
                        
                        var authPart = "";
                        if (authMode == "InfobaseOnly")
                        {
                            if (mode == "session" || action.Contains("--infobase")) // Аутентификация на уровне ИБ
                                authPart = $"--infobase-user={uParam} --infobase-pwd={pParam}";
                            else continue;
                        }
                        else if (authMode == "Auth") // Полная аутентификация (кластер + ИБ)
                        {
                            authPart = $"--cluster-user={uParam} --cluster-pwd={pParam}";
                            if (mode == "session" || action.Contains("--infobase")) // Добавляем параметры ИБ для сессий
                                authPart += $" --infobase-user={uParam} --infobase-pwd={pParam}";
                        }

                        var args = patterns[patternIdx](ras, mode, action, cidPart, authPart);
                        if (!string.IsNullOrEmpty(extraArgs)) args += " " + extraArgs; // Дополнительные аргументы
                        bool isFinalAttempt = (patternIdx == patterns.Count - 1) && (authMode == authModes.Last()) && (forceQuotes == quotingVariations.Last());
                        var res = await _racService.RunRacAsync(racPath, args, logErrors: isFinalAttempt); // Выполнение RAC
                        
                        if (res.ExitCode == 0)
                        {
                            if (updatePreferred) _racService.SetPreferredPattern(ras, patternIdx); // Сохраняем успешный шаблон
                            return res;
                        }

                        bool isAuthError = res.Error.Contains("аутентифицирован", StringComparison.OrdinalIgnoreCase) ||
                                           res.Error.Contains("Недостаточно прав", StringComparison.OrdinalIgnoreCase); // Ошибка аутентификации
                        bool isContextError = res.Error.Contains("Требуемый адрес", StringComparison.OrdinalIgnoreCase) ||
                                              res.Error.Contains("context", StringComparison.OrdinalIgnoreCase); // Ошибка контекста

                        if (!isAuthError && !isContextError) return new RacResult("", res.Error, -1);
                    }
                    return null;
                }
            }
            
            var clusterListRaw = await RunSmartRac("cluster", "list"); // Получение списка кластеров
            if (clusterListRaw.ExitCode != 0)
            {
                _logger.LogError("rac cluster list failed: {err}", clusterListRaw.Error);
                return BadRequest(new { error = $"Ошибка получения списка кластеров: {clusterListRaw.Error}" });
            }

            var clusters = RacParser.ParseClusters(clusterListRaw.Output);
            if (!clusters.Any())
            {
                 _logger.LogWarning("Не найдено кластеров для RAS {ras}", ras);
                 return BadRequest(new { error = "Не удалось найти ID кластера через rac" });
            }

            foreach (var cid in clusters.Keys)
            {
                var result = await RunSmartRac("session", "terminate", cid, $"--session={sessionId}");
                
                if (result.ExitCode == 0)
                {
                    _logger.LogInformation("Успешно завершена сессия {sess} для ИБ {ib} в кластере {cid}", sessionId, infobaseId, cid);
                    _auditService.LogAction(User.Identity?.Name ?? "Unknown", "TerminateSession", $"IB: {infobaseId}, Session: {sessionId} ({server})");
                    return Ok(new { message = "Session terminated" });
                }
                else
                {
                    _logger.LogWarning("rac terminate не удался (Код {code}): {err}", result.ExitCode, result.Error + " " + result.Output);
                }
            }

            return BadRequest(new { error = "Не удалось завершить сессию через rac (подробности в логах)" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка завершения сессии {sess}", sessionId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

}
