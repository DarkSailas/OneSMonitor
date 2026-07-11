using System.Collections.Concurrent;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

public class ServiceRestartHistoryService
{
    private readonly ConcurrentQueue<ServiceRestartRecord> _history = new();
    private const int MaxItems = 50;

    public void AddRecord(ServiceRestartRecord record)
    {
        _history.Enqueue(record);
        
        // Удаляем старые, если превышен лимит
        while (_history.Count > MaxItems)
        {
            _history.TryDequeue(out _);
        }
    }

    public List<ServiceRestartRecord> GetHistory()
    {
        // Возвращаем в обратном порядке: новые сверху
        return _history.OrderByDescending(x => x.StartTime).ToList();
    }
}
