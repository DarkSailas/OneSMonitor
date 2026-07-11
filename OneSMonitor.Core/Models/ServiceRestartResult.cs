namespace OneSMonitor.Core.Models;

/// <summary>Результат перезапуска службы 1С с очисткой кэша.</summary>
public sealed record ServiceRestartResult(
    bool    Success,
    string[] Log,
    string[] DeletedPaths,
    string?  TempPath,
    string[] CachePaths,
    long     TotalMs);
