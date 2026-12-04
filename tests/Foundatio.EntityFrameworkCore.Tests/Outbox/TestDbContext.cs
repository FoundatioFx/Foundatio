using Microsoft.EntityFrameworkCore;

namespace Foundatio.EntityFrameworkCore.Tests.Outbox;

public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>().Property(o => o.Status).HasMaxLength(50);
        modelBuilder.AddFoundatioOutbox();
    }
}

/// <summary>A context that never mapped the outbox.</summary>
public sealed class UnmappedDbContext(DbContextOptions<UnmappedDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
}

public sealed class Order
{
    public int Id { get; set; }
    public string Status { get; set; } = "New";
}
