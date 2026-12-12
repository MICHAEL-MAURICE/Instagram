namespace Instagram.Contracts;

/// <summary>
/// Marker for integration events. Every event is published inside an <see cref="EventEnvelope"/>
/// that carries identity, version and correlation metadata. Payload records are immutable and
/// additive-only: new optional fields may be added in a minor version, any breaking change
/// requires a new <see cref="EventTypeAttribute.Version"/> and a parallel consumer.
/// </summary>
public interface IIntegrationEvent;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EventTypeAttribute(string name, int version = 1) : Attribute
{
    public string Name { get; } = name;
    public int Version { get; } = version;
}

/// <summary>Wire format for every message on the bus.</summary>
public sealed record EventEnvelope
{
    /// <summary>Unique id of this message, used for consumer de-duplication (inbox).</summary>
    public required Guid MessageId { get; init; }
    public required string Type { get; init; }
    public required int Version { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }
    /// <summary>Correlates every message and request caused by one user action (e.g. one upload).</summary>
    public required string CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public required string Producer { get; init; }
    /// <summary>Serialized payload (JSON).</summary>
    public required string Payload { get; init; }
}

public static class EventTypes
{
    public static (string Name, int Version) Of<T>() where T : IIntegrationEvent => Of(typeof(T));

    public static (string Name, int Version) Of(Type t)
    {
        var attr = (EventTypeAttribute?)Attribute.GetCustomAttribute(t, typeof(EventTypeAttribute))
                   ?? throw new InvalidOperationException($"{t.Name} is missing [EventType]");
        return (attr.Name, attr.Version);
    }
}
