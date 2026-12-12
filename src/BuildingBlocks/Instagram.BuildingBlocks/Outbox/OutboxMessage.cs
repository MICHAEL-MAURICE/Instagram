using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Instagram.BuildingBlocks.Outbox;

/// <summary>
/// Transactional outbox row. Written in the SAME database transaction as the business state change,
/// so "state committed but event lost" (and the reverse) cannot happen. A relay publishes rows with
/// publisher confirms and marks them dispatched; publication is at-least-once, so consumers de-dup
/// on <see cref="Id"/> (= envelope MessageId).
/// </summary>
public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public string Type { get; set; } = "";
    public string Envelope { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
}

public interface IHasOutbox
{
    DbSet<OutboxMessage> OutboxMessages { get; }
}

public static class OutboxExtensions
{
    public static void ConfigureOutbox(this ModelBuilder b)
    {
        b.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasMaxLength(128);
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.HasIndex(x => new { x.DispatchedAt, x.CreatedAt }).HasFilter("\"DispatchedAt\" IS NULL");
        });
    }

    /// <summary>Stage an event in the outbox. Call before SaveChanges in the same unit of work.</summary>
    public static OutboxMessage AddOutboxEvent<T>(this IHasOutbox db, T evt, string producer, string? correlationId = null) where T : IIntegrationEvent
    {
        var env = EventSerializer.Wrap(evt, producer, correlationId);
        var msg = new OutboxMessage
        {
            Id = env.MessageId, Type = env.Type, CreatedAt = env.OccurredAt,
            Envelope = System.Text.Json.JsonSerializer.Serialize(env, EventSerializer.Options)
        };
        db.OutboxMessages.Add(msg);
        return msg;
    }
}
