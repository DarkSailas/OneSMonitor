using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;
using Microsoft.Extensions.Options;

namespace OneSMonitor.Api.Workers;

public class DumpMonitorWorker(
    ILogger<DumpMonitorWorker> logger,
    IOptions<OneSMonitorConfig> config,
    IZabbixSender zabbixSender) : BackgroundService
{
    private readonly OneSMonitorConfig _config = config.Value;
    private readonly IZabbixSender _zabbixSender = zabbixSender;
    private readonly HashSet<string> _knownDumps = new(StringComparer.OrdinalIgnoreCase);

    public int TotalDumpsDetected => _knownDumps.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("DumpMonitorWorker запущен. Отслеживание .dmp файлов 1С...");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dumpPath = _config.DumpPath;
                if (string.IsNullOrEmpty(dumpPath))
                {
                    dumpPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"1C\1cv8");
                }

                if (Directory.Exists(dumpPath))
                {
                    var dumpFiles = Directory.GetFiles(dumpPath, "*.dmp", SearchOption.AllDirectories);
                    
                    if (_knownDumps.Count > 1000) _knownDumps.Clear();

                    var newDumpsCount = 0;
                    var zabbixHost = _config.Zabbix?.DefaultHostName ?? "one_s_monitor";

                    foreach (var file in dumpFiles)
                    {
                        if (_knownDumps.Add(file))
                        {
                            newDumpsCount++;
                            var info = new FileInfo(file);
                            logger.LogWarning("Обнаружен новый дамп 1С: {file} ({size} MB, Created: {time})", 
                                file, (info.Length / 1024 / 1024), info.CreationTime);

                            var fileName = Path.GetFileName(file);
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await _zabbixSender.SendMetricAsync(zabbixHost, $"1c.dump.detected[{fileName}]", 1);
                                }
                                catch (Exception ex)
                                {
                                    logger.LogWarning(ex, "Ошибка отправки события дампа {file} в Zabbix", fileName);
                                }
                            }, stoppingToken);
                        }
                    }

                    if (newDumpsCount > 0 || _knownDumps.Count > 0)
                    {
                        await _zabbixSender.SendMetricAsync(zabbixHost, "1c.dumps.count", _knownDumps.Count);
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
