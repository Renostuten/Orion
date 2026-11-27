using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Orion.Application;

namespace Orion.Api;

[Authorize]
public sealed class OrionHub : Hub;

public sealed class LiveUpdates(IHubContext<OrionHub> hub, ILogger<LiveUpdates> logger) : IUpdates
{
    public async Task Changed()
    {
        try { await hub.Clients.All.SendAsync("Changed"); }
        catch (Exception ex) { logger.LogDebug("Live notification failed ({ExceptionType}).", ex.GetType().Name); }
    }
}
