using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

public interface IClusterDataProvider
{
    Task<ClusterDataResult> GetClusterDataAsync(ClusterInfo cluster, string racPath, CancellationToken ct);
    Task<string> RunSmartRacAsync(ClusterInfo cluster, string racPath, string mode, string action, string? clusterId = null);
}

public interface ISystemDataProvider
{
    Task<ServerMetrics> GetServerMetricsAsync(string host, CancellationToken ct);
    Task<List<ServiceStatus>> GetServiceStatusesAsync(string host, string environment, CancellationToken ct, bool licenceOnly = false);
    Task<(bool Success, string Message)> ControlServiceAsync(string host, string serviceName, string action, CancellationToken ct);
    Task<ServiceRestartResult> RestartWithCleanupAsync(string host, string serviceName, CancellationToken ct);
}

public record ClusterDataResult(
    List<InfoBaseStatus> Databases,
    List<WorkerProcessInfo> Processes,
    List<SessionDetail> Sessions,
    List<LockInfo> Locks,
    bool ClusterAvailable,
    string? ErrorMessage = null
);
