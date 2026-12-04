using System;
using Foundatio.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Maps the transactional outbox's table.</summary>
public static class OutboxModelBuilderExtensions
{
    /// <summary>The default name of the outbox table.</summary>
    public const string DefaultTableName = "FoundatioOutbox";

    /// <summary>
    /// Maps <see cref="OutboxMessage"/> to the outbox table, <c>FoundatioOutbox</c> unless you rename it, so your
    /// migrations create it. Call it in <c>OnModelCreating</c> of the DbContext you pass to <c>UseOutbox&lt;TContext&gt;()</c>.
    /// </summary>
    /// <returns>The entity's builder, to rename the table or move it to a schema, for example <c>.ToTable("Outbox", "messaging")</c>.</returns>
    /// <example>
    /// <code>
    /// protected override void OnModelCreating(ModelBuilder modelBuilder)
    /// {
    ///     modelBuilder.AddFoundatioOutbox();
    /// }
    /// </code>
    /// </example>
    public static EntityTypeBuilder<OutboxMessage> AddFoundatioOutbox(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var entity = modelBuilder.Entity<OutboxMessage>();
        entity.ToTable(DefaultTableName);
        entity.HasKey(m => m.Id);
        entity.Property(m => m.Id).HasMaxLength(128).ValueGeneratedNever();
        entity.Property(m => m.Destination).IsRequired();
        entity.Property(m => m.MessageType).HasMaxLength(256).IsRequired();
        entity.Property(m => m.Body).IsRequired();
        entity.Property(m => m.Headers).IsRequired();
        entity.Property(m => m.GroupKey).HasMaxLength(128);
        entity.Property(m => m.DeduplicationId).HasMaxLength(128);
        entity.Property(m => m.LastError).HasMaxLength(2000);
        // The claim reads due messages in (ParkedAt, CreatedAt) order, so it stops after the batch it takes instead of
        // sorting every due row. AvailableAt is included on SQL Server and PostgreSQL, so due rows are told from claimed
        // ones without reading the table; the annotations are theirs, and other providers ignore them.
        string[] included = [nameof(OutboxMessage.AvailableAt)];
        entity.HasIndex(m => new { m.ParkedAt, m.CreatedAt })
            .HasAnnotation("SqlServer:Include", included)
            .HasAnnotation("Npgsql:IndexInclude", included);
        return entity;
    }
}
