using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;
using System.Security.Claims;

namespace OneSMonitor.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly ILdapService _ldapService;
    private readonly OneSMonitorConfig _config;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        ILdapService ldapService,
        IOptions<OneSMonitorConfig> config,
        ILogger<AuthController> logger)
    {
        _ldapService = ldapService;
        _config = config.Value;
        _logger = logger;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
                return BadRequest(new { error = "Имя пользователя и пароль обязательны" });

            // Собираем все группы из конфигурации для фильтрации в AD
            var allConfigGroups = new List<string>();
            if (_config.Security.AdminGroups != null) allConfigGroups.AddRange(_config.Security.AdminGroups);
            if (!string.IsNullOrEmpty(_config.Security.AllowedAdGroup)) allConfigGroups.Add(_config.Security.AllowedAdGroup);
            if (_config.Security.Roles != null)
            {
                foreach (var role in _config.Security.Roles)
                    if (role?.AdGroups != null) allConfigGroups.AddRange(role.AdGroups);
            }

            var authResult = await _ldapService.ValidateUserAsync(request.Username, request.Password, allConfigGroups.Distinct().ToList());

            if (!authResult.Success)
                return Unauthorized(new { error = "Неверное имя пользователя или пароль" });

            var groups = authResult.Groups;
            var security = _config.Security;

            // ══ 1. Проверка AdminGroups — полный доступ ══
            var adminGroups = security.AdminGroups ?? [];
            // Обратная совместимость: если AdminGroups пуст, используем AllowedAdGroup
            if (adminGroups.Count == 0 && !string.IsNullOrEmpty(security.AllowedAdGroup))
                adminGroups = [security.AllowedAdGroup];

            var isAdmin = adminGroups.Any(ag =>
                groups.Any(g => string.Equals(g, ag, StringComparison.OrdinalIgnoreCase)));

            // ══ 2. Сопоставление AD-групп → роли ══
            var matchedRoles = new List<RoleDefinition>();
            foreach (var role in security.Roles ?? [])
            {
                if (role.AdGroups != null && role.AdGroups.Any(ag =>
                    groups.Any(g => string.Equals(g, ag, StringComparison.OrdinalIgnoreCase))))
                {
                    matchedRoles.Add(role);
                }
            }

            // ══ 3. Проверка доступа: пользователь должен быть admin или иметь хотя бы одну роль ══
            if (!isAdmin && matchedRoles.Count == 0)
            {
                _logger.LogWarning("Доступ запрещён для {User}: не найдена ни одна роль. Группы: {Groups}",
                    request.Username, string.Join(", ", groups));
                return Unauthorized(new
                {
                    error = "У пользователя нет прав на доступ. Обратитесь к администратору."
                });
            }

            // ══ 4. Агрегация разрешений из всех ролей ══
            var allTabs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allServers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allEnvs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allDatabases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (isAdmin)
            {
                allTabs.Add("*");
                allActions.Add("*");
                allServers.Add("*");
                allEnvs.Add("*");
                allServices.Add("*");
                allDatabases.Add("*");
            }

            foreach (var role in matchedRoles)
            {
                foreach (var t in role.Tabs ?? []) allTabs.Add(t);
                foreach (var a in role.Actions ?? []) allActions.Add(a);
                foreach (var s in role.AllowedServers ?? []) allServers.Add(s);
                foreach (var e in role.AllowedEnvironments ?? ["*"]) allEnvs.Add(e);
                foreach (var s in role.AllowedServices ?? ["*"]) allServices.Add(s);
                foreach (var d in role.AllowedDatabases ?? ["*"]) allDatabases.Add(d);
            }

            // ══ 5. Формирование Claims ══
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, request.Username),
                new("IsAdmin", isAdmin.ToString()),
                new("Tabs", string.Join(",", allTabs)),
                new("Actions", string.Join(",", allActions)),
                new("AllowedServers", string.Join(",", allServers)),
                new("AllowedEnvironments", string.Join(",", allEnvs)),
                new("AllowedServices", string.Join(",", allServices)),
                new("AllowedDatabases", string.Join(",", allDatabases))
            };

            // Роли как Claims
            if (isAdmin) claims.Add(new Claim(ClaimTypes.Role, "admin"));
            foreach (var role in matchedRoles)
                claims.Add(new Claim(ClaimTypes.Role, role.Name.ToLowerInvariant()));

            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            var principal = new ClaimsPrincipal(identity);

            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddHours(security.SessionTimeoutHours)
            });

            _logger.LogInformation("User {User} logged in. Admin={IsAdmin}, Roles=[{Roles}], Tabs=[{Tabs}]",
                request.Username, isAdmin,
                string.Join(",", matchedRoles.Select(r => r.Name)),
                string.Join(",", allTabs));

            return Ok(new
            {
                username = request.Username,
                isAdmin,
                roles = matchedRoles.Select(r => r.Name).ToList(),
                tabs = allTabs.ToList(),
                actions = allActions.ToList(),
                allowedServers = allServers.ToList(),
                allowedEnvironments = allEnvs.ToList(),
                allowedServices = allServices.ToList(),
                allowedDatabases = allDatabases.ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка при авторизации пользователя {User}", request.Username);
            try { await Console.Error.WriteLineAsync($"[AUTH ERROR] {DateTime.UtcNow:O} {ex}"); } catch { }
            return StatusCode(500, new { error = "Ошибка сервера. Попробуйте позже." });
        }
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Ok();
    }

    [HttpGet("user")]
    [Authorize]
    public IActionResult GetUser()
    {
        var isAdmin = User.FindFirst("IsAdmin")?.Value == "True";
        var tabs = User.FindFirst("Tabs")?.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var actions = User.FindFirst("Actions")?.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var allowedServers = User.FindFirst("AllowedServers")?.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var allowedEnvs = User.FindFirst("AllowedEnvironments")?.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var allowedServices = User.FindFirst("AllowedServices")?.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var allowedDatabases = User.FindFirst("AllowedDatabases")?.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];

        return Ok(new
        {
            username = User.Identity?.Name,
            isAdmin,
            roles = User.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).ToList(),
            tabs = tabs.ToList(),
            actions = actions.ToList(),
            allowedServers = allowedServers.ToList(),
            allowedEnvironments = allowedEnvs.ToList(),
            allowedServices = allowedServices.ToList(),
            allowedDatabases = allowedDatabases.ToList()
        });
    }

    /// <summary>Проверяет, имеет ли текущий пользователь указанное действие.</summary>
    public static bool HasAction(ClaimsPrincipal user, string action)
    {
        var actions = user.FindFirst("Actions")?.Value ?? "";
        if (actions.Contains('*')) return true;
        return actions.Split(',').Contains(action, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Проверяет, разрешён ли сервер для текущего пользователя (wildcard поддерживается).</summary>
    public static bool IsServerAllowed(ClaimsPrincipal user, string server)
    {
        var patterns = user.FindFirst("AllowedServers")?.Value ?? "*";
        if (patterns.Contains('*') && patterns.Trim() == "*") return true;

        foreach (var p in patterns.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = p.Trim();
            if (pattern == "*") return true;
            if (pattern.EndsWith('*'))
            {
                var prefix = pattern[..^1];
                if (server.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (string.Equals(pattern, server, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Проверяет, разрешён ли контур (Environment) для текущего пользователя.</summary>
    public static bool IsEnvironmentAllowed(ClaimsPrincipal user, string environment)
    {
        var envs = user.FindFirst("AllowedEnvironments")?.Value ?? "*";
        if (envs.Contains('*')) return true;
        return envs.Split(',').Contains(environment, StringComparer.OrdinalIgnoreCase);
    }
}

public class LoginRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}
