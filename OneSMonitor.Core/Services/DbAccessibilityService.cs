using System.Net.Sockets;
using OneSMonitor.Core.Models;
using Microsoft.Extensions.Logging;

namespace OneSMonitor.Core.Services;

public interface IDbAccessibilityService
{
    Task CheckAccessibilityAsync(InfoBaseStatus ib, CancellationToken ct);
}

public class DbAccessibilityService(ILogger<DbAccessibilityService> logger) : IDbAccessibilityService
{
    private readonly ILogger<DbAccessibilityService> _logger = logger;

    public async Task CheckAccessibilityAsync(InfoBaseStatus ib, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(ib.DbServer))
        {
            ib.IsAccessible = true; // Нет данных о сервере БД — пропускаем проверку
            return;
        }

        try
        {
            var host = ib.DbServer.Split(',')[0].Split('\\')[0].Trim();
            int port = GetDefaultPort(ib.DbmsType);

            // Если порт указан в строке сервера (например "Server,1434")
            if (ib.DbServer.Contains(','))
            {
                var parts = ib.DbServer.Split(',');
                if (parts.Length > 1 && int.TryParse(parts[1].Trim(), out var customPort))
                {
                    port = customPort;
                }
            }

            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(host, port, ct);
            
            // Таймаут 2 секунды на TCP-проверку порта
            var timeoutTask = Task.Delay(2000, ct);
            var completedTask = await Task.WhenAny(connectTask.AsTask(), timeoutTask);

            if (completedTask != timeoutTask && client.Connected)
            {
                ib.IsAccessible = true;
                ib.LastAccessError = null;
            }
            else
            {
                ib.IsAccessible = false;
                ib.LastAccessError = $"Таймаут подключения к {host}:{port}";
            }
        }
        catch (Exception ex)
        {
            ib.IsAccessible = false;
            ib.LastAccessError = ex.Message;
            _logger.LogWarning("Ошибка проверки доступности БД {Db}: {Msg}", ib.Name, ex.Message);
        }
    }

    private int GetDefaultPort(string dbmsType)
    {
        return dbmsType.ToLower() switch
        {
            var t when t.Contains("mssql") => 1433,
            var t when t.Contains("postgresql") => 5432,
            var t when t.Contains("oracle") => 1521,
            var t when t.Contains("db2") => 50000,
            _ => 1433 // По умолчанию MSSQL
        };
    }
}
