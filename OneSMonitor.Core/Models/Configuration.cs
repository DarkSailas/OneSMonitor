namespace OneSMonitor.Core.Models;

public class SecuritySettings
{
    public bool UseActiveDirectory { get; set; } = true;
    public List<string> AllowedAdDomains { get; set; } = new();
    /// <summary>Устаревшее поле — для обратной совместимости. Используйте AdminGroups + Roles.</summary>
    public string AllowedAdGroup { get; set; } = string.Empty;
    public string LdapUsername { get; set; } = string.Empty;
    public string LdapPassword { get; set; } = string.Empty;
    public int SessionTimeoutHours { get; set; } = 12;

    /// <summary>AD-группы с полным доступом ко всем разделам и действиям.</summary>
    public List<string> AdminGroups { get; set; } = [];

    /// <summary>Роли с гранулярным доступом: табы, действия, серверы.</summary>
    public List<RoleDefinition> Roles { get; set; } = [];
}

/// <summary>Определение роли пользователя в системе мониторинга.</summary>
public class RoleDefinition
{
    /// <summary>Имя роли (admin, operator, viewer)</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>AD-группы, соответствующие этой роли</summary>
    public List<string> AdGroups { get; set; } = [];
    /// <summary>Доступные табы: ["*"] или ["overview","services",...]</summary>
    public List<string> Tabs { get; set; } = [];
    /// <summary>Доступные действия: ["*"] или ["canControlServices","canRestartClean",...]</summary>
    public List<string> Actions { get; set; } = [];
    /// <summary>Доступные серверы: ["*"] или ["SPB-S-APP*","KZ-*"]</summary>
    public List<string> AllowedServers { get; set; } = ["*"];
    /// <summary>Доступные контуры: ["*"] или ["PROD", "DEV"]</summary>
    public List<string> AllowedEnvironments { get; set; } = ["*"];
    /// <summary>Фильтр служб 1С: шаблоны "Server:ServiceName" или "*". Пример: "spb-s-app10:*" — все службы на spb-s-app10.</summary>
    public List<string> AllowedServices { get; set; } = ["*"];
    /// <summary>Фильтр баз данных: шаблоны "Server:DbName" или "*". Пример: "*:Ювелирный торговый дом" — база с таким именем на любом сервере.</summary>
    public List<string> AllowedDatabases { get; set; } = ["*"];
}


public class ZabbixSettings
{
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; } = 10051;
    public string DefaultHostName { get; set; } = "one_s_monitor";
    /// <summary>Сжимать payload по zlib (ZBXD флаг 0x04). Zabbix 3.4+. Снижает трафик ~85%.</summary>
    public bool ZabbixCompressionEnabled { get; set; } = true;
}

public class LoggingSettings
{
    public string MinLevel { get; set; } = "Warning";
    public int RetentionDays { get; set; } = 30;
}

public class ZabbixMetricGroup
{
    public bool Enabled { get; set; } = true;
    public string Description { get; set; } = string.Empty;
    public List<string>? Environments { get; set; } // Список разрешенных контуров (PROD, DEV или null/пусто для всех)
}

public class CriticalAlertSettings
{
    // Настройки порогов вычисления и восстановления алертов
    public float HysteresisPct { get; set; } = 5f;
    public int RecoveryGracePeriodMin { get; set; } = 5;

    // Настройки порогов ресурсов
    public float CpuWarningThreshold { get; set; } = 90f;
    public int CpuWarningDurationMin { get; set; } = 0;
    public float CpuCriticalThreshold { get; set; } = 95f;
    public int CpuCriticalDurationMin { get; set; } = 0;
    
    public float RamWarningThreshold { get; set; } = 90f;
    public int RamWarningDurationMin { get; set; } = 0;
    public float RamCriticalThreshold { get; set; } = 95f;
    public int RamCriticalDurationMin { get; set; } = 0;

    public long DiskWarningThresholdGb { get; set; } = 10;
    public float DiskWarningThresholdPct { get; set; } = 85f;
    public int DiskWarningDurationMin { get; set; } = 0;

    public long DiskCriticalThresholdGb { get; set; } = 5;
    public float DiskCriticalThresholdPct { get; set; } = 95f;
    public int DiskCriticalDurationMin { get; set; } = 0;
    
    /// <summary>Список исключенных дисков в формате "Server:DiskName" (например, "kz-s-app01:P:")</summary>
    public List<string> ExcludedDisks { get; set; } = new();
}

public class ZabbixMetricsConfig
{
    public string Description { get; set; } = string.Empty;
    public CriticalAlertSettings CriticalAlerts { get; set; } = new();
    public Dictionary<string, ZabbixMetricGroup> Metrics { get; set; } = new();
}

/// <summary>Пункт меню навигации.</summary>
public class MenuItem
{
    /// <summary>Ключ вкладки (data-tab). Должен совпадать с id контентной секции tab-{Tab}.</summary>
    public string Tab { get; set; } = string.Empty;
    /// <summary>Отображаемый заголовок пункта меню.</summary>
    public string Title { get; set; } = string.Empty;
    /// <summary>Иконка Material Symbols (например "dns", "database").</summary>
    public string Icon { get; set; } = string.Empty;
    /// <summary>Показывать бейдж с количеством проблем (true/false).</summary>
    public bool ShowBadge { get; set; } = false;
    /// <summary>Порядок сортировки (меньше = выше).</summary>
    public int Order { get; set; } = 0;
    /// <summary>Роли, которым виден пункт. ["*"] — всем.</summary>
    public List<string> Roles { get; set; } = ["*"];
}

public class OneSMonitorConfig
{
    public int DataCollectionIntervalSeconds { get; set; } = 60;
    public int ZabbixReportIntervalSeconds { get; set; } = 60;
    public int ZabbixDetailedReportIntervalSeconds { get; set; } = 300;
    public int ZabbixThrottlingThreshold { get; set; } = 3;
    public int ZabbixLldIntervalMinutes { get; set; } = 60;
    public int IdleSessionThresholdHours { get; set; } = 6;

    public string RacPath { get; set; } = string.Empty;
    public string? DumpPath { get; set; }
    /// <summary>Базы данных, полностью исключённые из мониторинга (не собираются ни данные, ни метрики, ни блокировки).</summary>
    public List<string> ExcludedDatabases { get; set; } = new();
    /// <summary>Подстроки в DisplayName или ServiceName — службы с совпадением исключаются из мониторинга.</summary>
    public List<string> ServiceNameExcludes { get; set; } = ["8.1"];
    public SecuritySettings Security { get; set; } = new();
    public ZabbixSettings Zabbix { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();
    public List<ClusterInfo> Clusters { get; set; } = new();
    public List<string> LicenceServers { get; set; } = new();
    public List<string> LicenceServiceNames { get; set; } = ["LicenceServer21", "awusb", "DgAwEncx", "GLDS", "HASP Loader", "hasplms", "SBLicenceServer", "Guardant Control Center", "vhclient"];
    
    /// <summary>Серверы для мониторинга дисков и WMI-состояния (не привязанные к кластерам 1С).</summary>
    public List<string> MonitoredServers { get; set; } = new();

    /// <summary>Учётные данные для WMI-подключения к конкретным серверам (ключ — имя сервера).</summary>
    public Dictionary<string, ServerCredentials> ServerCredentials { get; set; } = new();

    public string? AppServiceHost { get; set; } = "spb-t-777";
    public string? AppServiceName { get; set; } = "OneSMonitor";

    /// <summary>Пункты меню навигации. Если не заданы — используется стандартный набор.</summary>
    public List<MenuItem> MenuItems { get; set; } = new();

    /// <summary>Настройки раздела Work Resources (RemoteApp машины).</summary>
    public WorkResourcesConfig WorkResources { get; set; } = new();
}

/// <summary>Конфигурация раздела Work Resources (RemoteApp/терминальные серверы).</summary>
public class WorkResourcesConfig
{
    /// <summary>Список RemoteApp серверов для мониторинга.</summary>
    public List<string> Servers { get; set; } = new();

    /// <summary>Брокер RemoteApp для получения групп, приложений и пользователей (опционально).</summary>
    public string? BrokerHost { get; set; }

    /// <summary>Интервал сбора данных в секундах.</summary>
    public int CollectionIntervalSeconds { get; set; } = 900;

    /// <summary>Интервал проверки RDP-порта в секундах (по умолчанию 900 = 15 минут).</summary>
    public int RdpCheckIntervalSeconds { get; set; } = 900;

    /// <summary>Количество попыток опроса RDP-порта при неудаче.</summary>
    public int RdpRetryCount { get; set; } = 3;

    /// <summary>Таймаут одного подключения к RDP-порту в миллисекундах.</summary>
    public int RdpConnectTimeoutMs { get; set; } = 2000;
}

/// <summary>Информация о процессе 1cv8/1cv8c на RemoteApp сервере.</summary>
public class RemoteAppProcessInfo
{
    public int Pid { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;
    public long MemoryMb { get; set; }
}

/// <summary>Информация о RemoteApp сервере для отображения в UI.</summary>
public class WorkResourceMachineInfo
{
    public string Server { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
    public string RdpStatus { get; set; } = "Unknown";
    public float CpuLoad { get; set; }
    public long FreeRamMb { get; set; }
    public long TotalRamMb { get; set; }
    public List<DiskInfo> Disks { get; set; } = new();
    public List<RemoteAppProcessInfo> Processes { get; set; } = new();
    public HashSet<string> ActiveAlerts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CriticalAlerts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long UptimeSeconds { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>Учётные данные для WMI-подключения к серверу.</summary>
public class ServerCredentials
{
    /// <summary>Имя пользователя в формате "domain\username" или ".\username" для локального.</summary>
    public string Username { get; set; } = string.Empty;
    /// <summary>Пароль пользователя.</summary>
    public string Password { get; set; } = string.Empty;
}
