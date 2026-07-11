namespace OneSMonitor.Api.Services;

public interface IStateService
{
    void SetLastStatus(object status);
    object? GetLastStatus();
}

public class StateService : IStateService
{
    private readonly object _lock = new();
    private object? _lastStatus;

    public void SetLastStatus(object status)
    {
        lock (_lock)
        {
            _lastStatus = status;
        }
    }

    public object? GetLastStatus()
    {
        lock (_lock)
        {
            return _lastStatus;
        }
    }
}
