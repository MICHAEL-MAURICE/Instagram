using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Instagram.Contracts;

namespace Instagram.BuildingBlocks.Messaging;

public static class EventSerializer
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly ConcurrentDictionary<string, Type> TypesByName = new();

    static EventSerializer()
    {
        foreach (var t in typeof(IIntegrationEvent).Assembly.GetTypes().Where(t => typeof(IIntegrationEvent).IsAssignableFrom(t) && !t.IsInterface))
        {
            var attr = t.GetCustomAttribute<EventTypeAttribute>();
            if (attr is not null) TypesByName[$"{attr.Name}.v{attr.Version}"] = t;
        }
    }

    public static EventEnvelope Wrap<T>(T evt, string producer, string? correlationId = null, string? causationId = null, Guid? messageId = null)
        where T : IIntegrationEvent
    {
        var (name, version) = EventTypes.Of(evt.GetType());
        return new EventEnvelope
        {
            MessageId = messageId ?? Guid.CreateVersion7(),
            Type = name,
            Version = version,
            OccurredAt = DateTimeOffset.UtcNow,
            CorrelationId = correlationId ?? Hosting.CorrelationContext.Current,
            CausationId = causationId,
            Producer = producer,
            Payload = JsonSerializer.Serialize(evt, evt.GetType(), Options)
        };
    }

    public static byte[] SerializeEnvelope(EventEnvelope env) => JsonSerializer.SerializeToUtf8Bytes(env, Options);
    public static EventEnvelope DeserializeEnvelope(ReadOnlySpan<byte> body) =>
        JsonSerializer.Deserialize<EventEnvelope>(body, Options) ?? throw new JsonException("Empty envelope");

    public static IIntegrationEvent DeserializePayload(EventEnvelope env)
    {
        if (!TypesByName.TryGetValue($"{env.Type}.v{env.Version}", out var t))
            throw new UnknownEventTypeException(env.Type, env.Version);
        return (IIntegrationEvent)(JsonSerializer.Deserialize(env.Payload, t, Options) ?? throw new JsonException("Empty payload"));
    }
}

public sealed class UnknownEventTypeException(string type, int version) : Exception($"Unknown event type {type} v{version}");

/// <summary>Throw from a handler to send a message straight to the DLQ without retries.</summary>
public sealed class PermanentFailureException(string message, Exception? inner = null) : Exception(message, inner);
