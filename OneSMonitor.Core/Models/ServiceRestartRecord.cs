namespace OneSMonitor.Core.Models;

public record ServiceRestartRecord(
    DateTime StartTime,
    string ServiceName,
    string Server,
    string Action,
    string StartedBy,
    string Result
);
