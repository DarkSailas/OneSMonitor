using Microsoft.AspNetCore.SignalR;
using OneSMonitor.Api.Services;

namespace OneSMonitor.Api.Hubs;

public class MonitoringHub : Hub
{
    private readonly IStateService _stateService;

    public MonitoringHub(IStateService stateService)
    {
        _stateService = stateService;
    }

    public override async Task OnConnectedAsync()
    {
        var lastStatus = _stateService.GetLastStatus();
        if (lastStatus != null)
        {
            await Clients.Caller.SendAsync("UpdateFullStatus", lastStatus);
        }
        await base.OnConnectedAsync();
    }
}
