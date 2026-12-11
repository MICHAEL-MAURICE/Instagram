using Instagram.BuildingBlocks.Outbox;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Instagram.Identity.Api;

public sealed class AppUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// PostgreSQL is used for identity because authentication needs strong consistency: unique
/// usernames/emails, password changes and lockouts must be linearizable, which a relational
/// primary gives cheaply at this data volume (one row per user).
/// </summary>
public sealed class IdentityDb(DbContextOptions<IdentityDb> options)
    : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>(options), IHasOutbox
{
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.HasDefaultSchema("identity");
        b.Entity<AppUser>().Property(u => u.DisplayName).HasMaxLength(64);
        b.ConfigureOutbox();
    }
}
