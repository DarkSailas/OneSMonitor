using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;
using System.Security.Claims;

namespace OneSMonitor.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/menu")]
public class MenuController : ControllerBase
{
    private readonly OneSMonitorConfig _config;

    public MenuController(IOptions<OneSMonitorConfig> config)
    {
        _config = config.Value;
    }

    /// <summary>
    /// Возвращает список пунктов меню навигации, отфильтрованный по ролям текущего пользователя.
    /// Если MenuItems не задан в конфигурации — возвращается стандартный набор.
    /// </summary>
    [HttpGet]
    public IActionResult GetMenu()
    {
        var items = _config.MenuItems;
        if (items == null || items.Count == 0)
        {
            items = GetDefaultMenuItems();
        }

        // Получаем роли текущего пользователя
        var userRoles = User.Claims
            .Where(c => c.Type == ClaimTypes.Role)
            .Select(c => c.Value.ToLowerInvariant())
            .ToHashSet();
        var isAdmin = User.FindFirst("IsAdmin")?.Value == "True";

        // Фильтруем пункты меню по ролям
        var filtered = items.Where(item =>
        {
            // Если Roles не заданы или ["*"] — показываем всем
            if (item.Roles == null || item.Roles.Count == 0 || item.Roles.Contains("*"))
                return true;
            // Админам показываем всё
            if (isAdmin) return true;
            // Проверяем пересечение ролей пользователя с ролями пункта меню
            return item.Roles.Any(r => userRoles.Contains(r.ToLowerInvariant()));
        }).ToList();

        // Сортируем по Order
        var sorted = filtered.OrderBy(i => i.Order).ToList();

        return Ok(sorted);
    }

    private static List<MenuItem> GetDefaultMenuItems()
    {
        return new List<MenuItem>
        {
            new() { Tab = "overview",       Title = "Обзор",              Icon = "home",             ShowBadge = true,  Order = 10, Roles = ["*"] },
            new() { Tab = "servers",        Title = "Серверы",            Icon = "dns",              ShowBadge = true,  Order = 20, Roles = ["*"] },
            new() { Tab = "databases",      Title = "Базы",               Icon = "database",         ShowBadge = true,  Order = 30, Roles = ["*"] },
            new() { Tab = "services",       Title = "Службы 1С",          Icon = "vital_signs",      ShowBadge = true,  Order = 40, Roles = ["*"] },
            new() { Tab = "processes",      Title = "Процессы",           Icon = "memory",           ShowBadge = true,  Order = 50, Roles = ["*"] },
            new() { Tab = "sessions",       Title = "Сессии",             Icon = "group",            ShowBadge = true,  Order = 60, Roles = ["*"] },
            new() { Tab = "workresources",  Title = "Work Resources",     Icon = "desktop_windows",  ShowBadge = true,  Order = 65, Roles = ["admin"] },
            new() { Tab = "licenses",       Title = "Лицензии",           Icon = "badge",            ShowBadge = true,  Order = 70, Roles = ["*"] },
            new() { Tab = "licenceservers", Title = "Серверы лицензий",   Icon = "key",              ShowBadge = true,  Order = 80, Roles = ["*"] },
            new() { Tab = "ras",            Title = "Службы RAS",         Icon = "account_tree",     ShowBadge = true,  Order = 90, Roles = ["*"] },
            new() { Tab = "monitor",        Title = "OneS Monitor",       Icon = "settings_suggest", ShowBadge = false, Order = 100, Roles = ["*"] },
            new() { Tab = "zabbix",         Title = "Zabbix",             Icon = "monitoring",       ShowBadge = false, Order = 110, Roles = ["*"] },
            new() { Tab = "logs",           Title = "Файлы логов",        Icon = "folder_open",      ShowBadge = false, Order = 120, Roles = ["*"] },
            new() { Tab = "audit",          Title = "Журнал действий",    Icon = "assignment",       ShowBadge = false, Order = 130, Roles = ["*"] },
            new() { Tab = "terminal",       Title = "Терминал",           Icon = "terminal",         ShowBadge = false, Order = 140, Roles = ["admin"] },
        };
    }
}