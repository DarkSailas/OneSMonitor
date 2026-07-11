using System.Text;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

public interface ILogService
{
    IEnumerable<LogEntry> GetLatestLogs(int count = 100);
    void Clear();
}

public class LogService : ILogService, ILoggerProvider, IAsyncDisposable
{
    private readonly ConcurrentQueue<LogEntry> _logs = new();
    private readonly int _maxMemoryLogs = 500;
    private readonly LoggingSettings _settings;
    private readonly string _logFilePath = Path.Combine(AppContext.BaseDirectory, "logs", "app.log");
    
    private StreamWriter? _writer;
    private readonly Timer _flushTimer;
    private readonly object _writerLock = new();
    private readonly IServiceProvider _serviceProvider;
    private Microsoft.AspNetCore.SignalR.IHubContext<OneSMonitor.Api.Hubs.MonitoringHub>? _hubContext;

    public LogService(IOptions<OneSMonitorConfig> config, IServiceProvider serviceProvider)
    {
        _settings = config.Value.Logging;
        _serviceProvider = serviceProvider;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_logFilePath)!);
            CleanupOldLogs();

            // Буферизованная запись (Flush каждые 2 сек)
            var fs = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, true);
            _writer = new StreamWriter(fs, Encoding.UTF8, 4096) { AutoFlush = false };
            _flushTimer = new Timer(_ => FlushLogs(), null, 2000, 2000);
        }
        catch (Exception ex)
        {
            // Если не можем писать в файл — работаем только с памятью
            try { Console.Error.WriteLine($"[LOGSERVICE INIT ERROR] {DateTime.UtcNow:O} {ex}"); } catch { }
            _flushTimer = new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void FlushLogs()
    {
        lock (_writerLock)
        {
            try { _writer?.Flush(); } catch { }
        }
    }

    public IEnumerable<LogEntry> GetLatestLogs(int count = 100)
    {
        return _logs.Reverse().Take(count).Reverse();
    }

    public void Clear()
    {
        while (_logs.TryDequeue(out _)) { }
        lock (_writerLock)
        {
            try
            {
                _writer?.Dispose();
                File.WriteAllText(_logFilePath, string.Empty);
                var fs = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, true);
                _writer = new StreamWriter(fs, Encoding.UTF8, 4096) { AutoFlush = false };
            }
            catch { }
        }
    }

    private void CleanupOldLogs()
    {
        try
        {
            var logsDir = Path.GetDirectoryName(_logFilePath)!;
            var files = Directory.GetFiles(logsDir, "*.log*");
            var threshold = DateTime.UtcNow.AddDays(-_settings.RetentionDays);

            foreach (var file in files)
            {
                var fi = new FileInfo(file);
                if (fi.LastWriteTimeUtc < threshold)
                {
                    fi.Delete();
                }
            }
        }
        catch { }
    }

    public ILogger CreateLogger(string categoryName) => new MemoryLogger(this, categoryName, _settings);

    public void Dispose()
    {
        _flushTimer?.Dispose();
        lock (_writerLock)
        {
            if (_writer != null)
            {
                _writer.Flush();
                _writer.Dispose();
                _writer = null;
            }
        }
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        _flushTimer?.Dispose();
        if (_writer != null)
        {
            await _writer.FlushAsync();
            await _writer.DisposeAsync();
            _writer = null;
        }
        GC.SuppressFinalize(this);
    }

    internal void AddLog(LogEntry entry)
    {
        _logs.Enqueue(entry);
        
        while (_logs.Count > _maxMemoryLogs)
        {
            _logs.TryDequeue(out _);
        }

        try
        {
            var logLine = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss}] [{entry.Level}] {entry.Message}";
            if (!string.IsNullOrEmpty(entry.Exception)) logLine += Environment.NewLine + entry.Exception;

            // Отправка клиентам через SignalR
            try
            {
                _hubContext ??= _serviceProvider.GetService<Microsoft.AspNetCore.SignalR.IHubContext<OneSMonitor.Api.Hubs.MonitoringHub>>();
                if (_hubContext != null)
                {
                    _ = _hubContext.Clients.All.SendAsync("NewLogLine", logLine);
                }
            }
            catch { }

            lock (_writerLock)
            {
                if (_writer != null)
                {
                    // Ротация при превышении размера (10 MB)
                    if (_writer.BaseStream.Length > 10 * 1024 * 1024)
                    {
                        _writer.Dispose();
                        RotateLogs();
                        var fs = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, true);
                        _writer = new StreamWriter(fs, Encoding.UTF8, 4096) { AutoFlush = false };
                    }
                    _writer.WriteLine(logLine);
                }
            }
        }
        catch { }
    }

    private void RotateLogs()
    {
        try
        {
            var logsDir = Path.GetDirectoryName(_logFilePath)!;
            for (int i = 4; i >= 1; i--)
            {
                var oldFile = Path.Combine(logsDir, i == 1 ? "app.log" : $"app.log.{i - 1}");
                var newFile = Path.Combine(logsDir, $"app.log.{i}");
                if (File.Exists(oldFile))
                {
                    if (File.Exists(newFile)) File.Delete(newFile);
                    File.Move(oldFile, newFile);
                }
            }
        }
        catch { }
    }

    private class MemoryLogger : ILogger
    {
        private readonly LogService _parent;
        private readonly string _category;
        private readonly LoggingSettings _settings;

        public MemoryLogger(LogService parent, string category, LoggingSettings settings)
        {
            _parent = parent;
            _category = category;
            _settings = settings;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel)
        {
            if (!Enum.TryParse<LogLevel>(_settings.MinLevel, true, out var minLevel))
                minLevel = LogLevel.Warning;

            return logLevel >= minLevel;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var entry = new LogEntry
            {
                Timestamp = DateTime.UtcNow,
                Level = logLevel.ToString(),
                Message = formatter(state, exception),
                Exception = exception?.ToString()
            };

            _parent.AddLog(entry);
        }
    }
}
