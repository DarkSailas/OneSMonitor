using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace OneSMonitor.Api.Services
{
    public interface IAuditService
    {
        void LogAction(string user, string action, string target, string result = "Success");
        List<AuditEntry> GetLatestEntries(int count = 100);
    }

    public class AuditEntry
    {
        public DateTime Timestamp { get; set; }
        public string User { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Result { get; set; } = string.Empty;
    }

    public class AuditService : IAuditService
    {
        private readonly List<AuditEntry> _entries = new();
        private readonly string _logPath;
        private readonly object _lock = new();

        public AuditService()
        {
            _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "audit_log.json");
            Load();
        }

        public void LogAction(string user, string action, string target, string result = "Success")
        {
            var entry = new AuditEntry
            {
                Timestamp = DateTime.UtcNow,
                User = user,
                Action = action,
                Target = target,
                Result = result
            };

            lock (_lock)
            {
                _entries.Insert(0, entry);
                if (_entries.Count > 1000) _entries.RemoveAt(_entries.Count - 1);
            }

            // Асинхронная дозапись в файл (PERF-01)
            _ = Task.Run(() =>
            {
                try
                {
                    lock (_lock)
                    {
                        var json = JsonConvert.SerializeObject(entry);
                        File.AppendAllText(_logPath, json + Environment.NewLine);
                    }
                }
                catch { /* Ignore */ }
            });
        }

        public List<AuditEntry> GetLatestEntries(int count = 100)
        {
            lock (_lock)
            {
                return _entries.Take(count).ToList();
            }
        }

        private void Save() { /* Больше не используется для каждого лога */ }

        private void Load()
        {
            try
            {
                if (File.Exists(_logPath))
                {
                    var lines = File.ReadAllLines(_logPath);
                    var data = new List<AuditEntry>();
                    foreach (var line in lines)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try 
                        {
                            var entry = JsonConvert.DeserializeObject<AuditEntry>(line);
                            if (entry != null) data.Add(entry);
                        }
                        catch { /* Skip corrupted line */ }
                    }

                    lock (_lock)
                    {
                        _entries.Clear();
                        // Сортируем по убыванию времени и берем последние 1000
                        _entries.AddRange(data.OrderByDescending(e => e.Timestamp).Take(1000));
                    }
                }
            }
            catch { /* Ignore */ }
        }
    }
}
