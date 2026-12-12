using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.Components;
using System.Text.Json;

namespace Instagram.Web.Services;

/// <summary>SignalR connection to the notifications hub (WebSocket, Redis backplane on the server side).</summary>
public sealed class Realtime(NavigationManager nav, Session session) : IAsyncDisposable
{
    private HubConnection? _hub;
    public event Action<string, JsonElement>? Received;
    public HubConnectionState State => _hub?.State ?? HubConnectionState.Disconnected;
    public int Unread { get; set; }

    public async Task StartAsync()
    {
        if (_hub is not null || !session.IsSignedIn) return;
        _hub = new HubConnectionBuilder()
            .WithUrl(nav.ToAbsoluteUri("hubs/notifications"), o => o.AccessTokenProvider = () => Task.FromResult(session.Current?.AccessToken))
            .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)])
            .Build();
        foreach (var kind in new[] { "notification", "message", "media", "feed" })
            _hub.On<JsonElement>(kind, payload =>
            {
                if (kind is "notification" or "message") Unread++;
                Received?.Invoke(kind, payload);
            });
        try { await _hub.StartAsync(); } catch { /* the UI keeps working without realtime; reconnect on next navigation */ _hub = null; }
    }

    public async Task StopAsync()
    {
        if (_hub is not null) { await _hub.DisposeAsync(); _hub = null; }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
