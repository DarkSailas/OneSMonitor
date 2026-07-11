namespace OneSMonitor.Core.Models;

/// <summary>
/// DTO без аллокаций для результата парсинга одного блока вывода RAC.
/// Используется как временный контейнер при разборе вывода rac.exe.
/// </summary>
public readonly record struct RacBlockResult(
    string Key,
    string Value
);

/// <summary>
/// Результат парсинга кластера — лёгковесная структура (ID + имя).
/// </summary>
public readonly record struct ClusterDataResult(
    string Id,
    string Name
);

/// <summary>
/// Результат парсинга информационной базы (упрощённый: ID + имя).
/// </summary>
public readonly record struct InfoBaseEntry(
    string Id,
    string Name
);

/// <summary>
/// Результат парсинга сессии — минимальный набор полей для быстрой обработки.
/// </summary>
public readonly record struct SessionEntry(
    string SessionId,
    string InfoBaseId,
    string UserName,
    string AppId,
    string Host,
    long DurationCurrent,
    long MemoryCurrent
);

/// <summary>
/// Результат парсинга рабочего процесса кластера (rphost).
/// </summary>
public readonly record struct ProcessEntry(
    string Pid,
    string InternalId,
    string Host,
    int Connections,
    long MemorySize,
    long MemoryCurrent,
    int Capacity,
    bool IsEnable,
    string Running,
    int FailCount
);

/// <summary>
/// Результат парсинга блокировки объекта.
/// </summary>
public readonly record struct LockEntry(
    string InfoBaseId,
    string SessionId,
    string ObjectType,
    string LockedAt
);

/// <summary>
/// Результат парсинга регламентного задания.
/// </summary>
public readonly record struct JobEntry(
    string Id,
    string Name,
    string State,
    string StartedAt,
    string FinishedAt
);