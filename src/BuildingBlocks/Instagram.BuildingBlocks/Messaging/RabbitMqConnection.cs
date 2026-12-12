using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Instagram.BuildingBlocks.Messaging;

/// <summary>
/// Singleton, lazily-created, auto-recovering AMQP connection. Connection loss (scenario 13)
/// is handled by the client's automatic recovery (connection + topology); callers that hit a
/// closed channel get an exception and retry through the outbox/consumer retry paths.
/// </summary>
public sealed class RabbitMqConnection(IOptions<RabbitMqOptions> options, ILogger<RabbitMqConnection> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;
    public RabbitMqOptions Options => options.Value;
    public bool IsConnected => _connection is { IsOpen: true };

    public async Task<IConnection> GetAsync(CancellationToken ct = default)
    {
        if (_connection is { IsOpen: true }) return _connection;
        await _gate.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true }) return _connection;
            if (_connection is not null)
            {
                // A recovering connection may come back on its own; give it a moment before replacing it.
                try { await _connection.DisposeAsync(); } catch { /* ignore */ }
            }
            var o = options.Value;
            var factory = new ConnectionFactory
            {
                HostName = o.Host, Port = o.Port, UserName = o.Username, Password = o.Password, VirtualHost = o.VirtualHost,
                AutomaticRecoveryEnabled = true, TopologyRecoveryEnabled = true,
                NetworkRecoveryInterval = TimeSpan.FromSeconds(3),
                RequestedHeartbeat = TimeSpan.FromSeconds(15),
                ClientProvidedName = $"{AppDomain.CurrentDomain.FriendlyName}@{Environment.MachineName}"
            };
            _connection = await factory.CreateConnectionAsync(ct);
            _connection.ConnectionShutdownAsync += (_, e) => { logger.LogWarning("RabbitMQ connection shutdown: {Reason}", e.ReplyText); return Task.CompletedTask; };
            _connection.RecoverySucceededAsync += (_, _) => { logger.LogInformation("RabbitMQ connection recovered"); return Task.CompletedTask; };
            logger.LogInformation("Connected to RabbitMQ {Host}:{Port}", o.Host, o.Port);
            return _connection;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }
}
