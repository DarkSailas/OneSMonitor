using System.Collections.Concurrent;

namespace OneSMonitor.Api.Services;

/// <summary>Снапшот Health Score для исторического графика.</summary>
/// <param name="Timestamp">Время замера (UTC)</param>
/// <param name="Score">Индекс здоровья 0–100</param>
/// <param name="TotalAlerts">Общее кол-во активных алертов</param>
public record HealthSnapshot(DateTime Timestamp, int Score, int TotalAlerts);

public interface IHealthTimelineService
{
    void Record(int score, int totalAlerts);
    IReadOnlyList<HealthSnapshot> GetHistory();
}

/// <summary>
/// Хранит историю Health Score за последние ~2 часа (макс. 120 точек).
/// Один снапшот ≈ каждую минуту (или каждый цикл мониторинга).
/// </summary>
public class HealthTimelineService : IHealthTimelineService
{
    private const int MaxPoints = 120;
    private readonly ConcurrentQueue<HealthSnapshot> _queue = new();

    public void Record(int score, int totalAlerts)
    {
        _queue.Enqueue(new HealthSnapshot(DateTime.UtcNow, score, totalAlerts));
        while (_queue.Count > MaxPoints)
            _queue.TryDequeue(out _);
    }

    public IReadOnlyList<HealthSnapshot> GetHistory() => [.. _queue];
}
