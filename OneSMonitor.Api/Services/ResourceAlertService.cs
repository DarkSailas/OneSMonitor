using System.Collections.Concurrent;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

public interface IResourceAlertService
{
    void ProcessMetrics(ServerMetrics metrics, ZabbixMetricsConfig config);
}

public class ResourceAlertService : IResourceAlertService
{
    private readonly ConcurrentDictionary<string, DateTime> _alertStartTime = new();
    private readonly ConcurrentDictionary<string, DateTime> _recoveryStartTime = new();

    public void ProcessMetrics(ServerMetrics metrics, ZabbixMetricsConfig config)
    {
        var server = metrics.Server;
        var alertCfg = config.CriticalAlerts;

        // КРИТИЧНО: Очищаем старые алерты перед пересчетом, 
        // так как metrics может быть из кэша и содержать неактуальные данные.
        metrics.ActiveAlerts.Clear();
        metrics.CriticalAlerts.Clear();
        
        var hP = alertCfg.HysteresisPct; // Гистерезис для снятия алерта
        TimeSpan recoveryGrace = TimeSpan.FromMinutes(alertCfg.RecoveryGracePeriodMin);

        // 1. CPU
        CheckAlert(server, "CPU", metrics.CpuLoad > alertCfg.CpuWarningThreshold, metrics.CpuLoad < (alertCfg.CpuWarningThreshold - hP), metrics.ActiveAlerts, TimeSpan.FromMinutes(alertCfg.CpuWarningDurationMin), recoveryGrace);
        CheckAlert(server, "CPU_Critical", metrics.CpuLoad >= alertCfg.CpuCriticalThreshold, metrics.CpuLoad < (alertCfg.CpuCriticalThreshold - hP), metrics.CriticalAlerts, TimeSpan.FromMinutes(alertCfg.CpuCriticalDurationMin), recoveryGrace);

        // 2. RAM
        var ramUsedPct = metrics.TotalRamMb > 0 ? (1.0f - (float)metrics.FreeRamMb / metrics.TotalRamMb) * 100f : 0;
        CheckAlert(server, "RAM", ramUsedPct > alertCfg.RamWarningThreshold, ramUsedPct < (alertCfg.RamWarningThreshold - hP), metrics.ActiveAlerts, TimeSpan.FromMinutes(alertCfg.RamWarningDurationMin), recoveryGrace);
        CheckAlert(server, "RAM_Critical", ramUsedPct >= alertCfg.RamCriticalThreshold, ramUsedPct < (alertCfg.RamCriticalThreshold - hP), metrics.CriticalAlerts, TimeSpan.FromMinutes(alertCfg.RamCriticalDurationMin), recoveryGrace);

        // 3. Диски
        foreach (var disk in metrics.Disks)
        {
            var diskNameNormalized = disk.Name?.EndsWith(":") == true ? disk.Name : disk.Name + ":";
            var exclusionKey = $"{server}:{diskNameNormalized}";
            if (alertCfg.ExcludedDisks.Any(e => e.Equals(exclusionKey, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var diskKey = $"Disk {disk.Name}";
            var critKey = $"{diskKey}_Critical";
            
            // Предупреждение
            float diskUsedPct = disk.SizeGb > 0 ? (1.0f - (float)disk.FreeGb / disk.SizeGb) * 100f : 0;
            bool isDiskWarning = diskUsedPct >= alertCfg.DiskWarningThresholdPct;
            bool isDiskWarningRecovered = diskUsedPct < (alertCfg.DiskWarningThresholdPct - hP);
            CheckAlert(server, diskKey, isDiskWarning, isDiskWarningRecovered, metrics.ActiveAlerts, TimeSpan.FromMinutes(alertCfg.DiskWarningDurationMin), recoveryGrace);
            
            // Критическая ошибка
            // Алертим по проценту ИЛИ если осталось меньше 1ГБ (жесткий минимум для системы)
            bool isDiskCrit = (diskUsedPct >= alertCfg.DiskCriticalThresholdPct) || (disk.FreeGb < 1);
            bool isDiskCritRecovered = (diskUsedPct < (alertCfg.DiskCriticalThresholdPct - hP)) && (disk.FreeGb >= 2);
            CheckAlert(server, critKey, isDiskCrit, isDiskCritRecovered, metrics.CriticalAlerts, TimeSpan.FromMinutes(alertCfg.DiskCriticalDurationMin), recoveryGrace);
        }
    }

    private void CheckAlert(string server, string resource, bool isViolating, bool isRecovered, HashSet<string> targetList, TimeSpan duration, TimeSpan recoveryGrace)
    {
        var key = $"{server}:{resource}";
        var now = DateTime.UtcNow;

        if (isViolating)
        {
            // Если нарушение есть — сбрасываем таймер восстановления
            _recoveryStartTime.TryRemove(key, out _);

            var startTime = _alertStartTime.GetOrAdd(key, now);
            if (now - startTime >= duration)
            {
                targetList.Add(resource);
            }
        }
        else if (isRecovered)
        {
            // Если состояние "хорошее" — запускаем таймер снятия алерта (Grace Period)
            var recoveryStart = _recoveryStartTime.GetOrAdd(key, now);
            if (now - recoveryStart >= recoveryGrace)
            {
                _alertStartTime.TryRemove(key, out _);
                _recoveryStartTime.TryRemove(key, out _);
            }
            else
            {
                // Пока идет Grace Period — если алерт уже был активен (прошел duration), держим его в списке
                if (_alertStartTime.TryGetValue(key, out var startTime) && (now - startTime >= duration))
                {
                    targetList.Add(resource);
                }
            }
        }
        else
        {
            // Состояние "серое" (между Threshold и Recovery) — ничего не сбрасываем, держим текущий статус
            if (_alertStartTime.TryGetValue(key, out var startTime) && (now - startTime >= duration))
            {
                targetList.Add(resource);
            }
        }
    }
}
