using OneSMonitor.Core.Models;
using Microsoft.Extensions.Options;

namespace OneSMonitor.Api.Workers;

public class DumpMonitorWorker(
    ILogger<DumpMonitorWorker> logger,
    IOptions<OneSMonitorConfig> config) : BackgroundService
{
    private readonly OneSMonitorConfig _config = config.Value;
    private readonly HashSet<string> _knownDumps = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("DumpMonitorWorker запущен. Отслеживание .dmp файлов...");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dumpPath = _config.DumpPath;
                if (string.IsNullOrEmpty(dumpPath))
                {
                    // Дефолтный путь 1С в Windows
                    dumpPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"1C\1cv8");
                }

                if (Directory.Exists(dumpPath))
                {
                    var dumpFiles = Directory.GetFiles(dumpPath, "*.dmp", SearchOption.AllDirectories);
                    
                    // Ротация кэша: если файлов стало слишком много (например, после сбоя), 
                    // очищаем старые записи, чтобы не раздувать RAM.
                    if (_knownDumps.Count > 1000) _knownDumps.Clear();

                    foreach (var file in dumpFiles)
                    {
                        if (_knownDumps.Add(file))
                        {
                            var info = new FileInfo(file);
                            logger.LogWarning("Обнаружен новый дамп 1С: {file} ({size} MB, Created: {time})", 
                                file, (info.Length / 1024 / 1024), info.CreationTime);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Ошибка в DumpMonitorWorker");
            }

            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
    }
}
