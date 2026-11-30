using Microsoft.AspNetCore.SignalR;

public class LiveHub : Hub
{
    public Task Subscribe(string device) => Groups.AddToGroupAsync(Context.ConnectionId, device);
    public Task Unsubscribe(string device) => Groups.RemoveFromGroupAsync(Context.ConnectionId, device);
}