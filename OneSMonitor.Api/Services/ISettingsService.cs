using Microsoft.Extensions.Options;
using OneSMonitor.Core.Models;

namespace OneSMonitor.Api.Services;

public interface ISettingsService
{
    int GetDataCollectionInterval();
    void SetDataCollectionInterval(int seconds);
}

public class SettingsService : ISettingsService
{
    private int _intervalSeconds;

    public SettingsService(IOptions<OneSMonitorConfig> config)
    {
        _intervalSeconds = config.Value.DataCollectionIntervalSeconds <= 0 ? 60 : config.Value.DataCollectionIntervalSeconds;
    }

    public int GetDataCollectionInterval() => Interlocked.CompareExchange(ref _intervalSeconds, 0, 0);

    public void SetDataCollectionInterval(int seconds)
    {
        if (seconds >= 10 && seconds <= 600)
        {
            Interlocked.Exchange(ref _intervalSeconds, seconds);
        }
    }
}
