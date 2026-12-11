using System.Collections.Concurrent;
using Instagram.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Instagram.Notifications.Api;

/// <summary>
/// Clients join a per-user group; any instance can deliver to any user because the Redis
/// backplane fans hub messages out to every instance. Messages are tiny signals ("2 new posts",
/// "x liked your post"); clients fetch content through the normal APIs.
/// </summary>
[Authorize]
public sealed class NotificationHub(ConnectionTracker tracker) : Hub
{
    public static string Group(Guid userId) => $"user:{userId:N}";

    public override async Task OnConnectedAsync()
    {
        var user = Context.User!.GetUserId();
        tracker.Connected(user);
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(user));
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        tracker.Disconnected(Context.User!.GetUserId());
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>Users connected to THIS instance, used to drop feed signals for users nobody is listening for.</summary>
public sealed class ConnectionTracker
{
    private readonly ConcurrentDictionary<Guid, int> _counts = new();
    public void Connected(Guid u) => _counts.AddOrUpdate(u, 1, (_, n) => n + 1);
    public void Disconnected(Guid u) { if (_counts.AddOrUpdate(u, 0, (_, n) => n - 1) <= 0) _counts.TryRemove(u, out _); }
    public bool IsConnected(Guid u) => _counts.ContainsKey(u);
    public int Count => _counts.Count;
}
