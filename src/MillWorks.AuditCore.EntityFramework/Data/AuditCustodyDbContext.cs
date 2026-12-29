using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.EntityFramework.Data;

/// <summary>Local custody shared by the full audit store and a dedicated business source.</summary>
public abstract class AuditCustodyDbContext(DbContextOptions options) : DbContext(options)
{
    /// <summary>
    /// Transactional outbox for audit envelope handoff. Written by
    /// <c>TransactionalOutboxSink</c> inside the consumer's transaction,
    /// drained by <c>AuditOutboxDrainer</c> to the audit DbContext.
    /// </summary>
    public virtual DbSet<AuditOutboxEntity> AuditOutbox { get; set; } = null!;

    public DbSet<AuditOutboxOperation> AuditOutboxOperations => Set<AuditOutboxOperation>();
    public DbSet<AuditOutboxFailureHandoff> AuditOutboxFailureHandoffs => Set<AuditOutboxFailureHandoff>();
    public DbSet<AuditOutboxResolution> AuditOutboxResolutions => Set<AuditOutboxResolution>();

    private protected static void ConfigureCustody(ModelBuilder modelBuilder, string schema, bool isSqlite, bool isInMemory)
    {
        // AuditOutboxEntity configuration (transactional outbox for audit envelope handoff)
        modelBuilder.Entity<AuditOutboxEntity>(entity =>
        {
            entity.ToTable("AuditOutbox", schema);
            entity.HasKey(static e => e.Id);

            entity.Property(static e => e.Status)
                .HasConversion<int>()
                .HasDefaultValue(AuditOutboxStatus.Pending)
                .HasSentinel((AuditOutboxStatus)0);

            entity.Property(static e => e.EnvelopeVersion)
                .HasDefaultValue(1);

            entity.HasIndex(static e => e.CreatedAt)
                .HasDatabaseName("IX_AuditOutbox_CreatedAt");

            entity.HasIndex(static e => e.IdempotencyKey)
                .IsUnique()
                .HasDatabaseName("UX_AuditOutbox_IdempotencyKey");

            entity.Property(static e => e.LeaseOwner)
                .HasMaxLength(100);

            entity.HasIndex(static e => new { e.Status, e.NextRetryAt, e.LeaseExpiresAt, e.CreatedAt })
                .HasDatabaseName("IX_AuditOutbox_Claimable");

            entity.HasIndex(static e => new { e.Status, e.CompletedAt, e.Id })
                .HasDatabaseName("IX_AuditOutbox_Status_CompletedAt_Id");

            if (isInMemory)
            {
                // InMemory: property initializers handle defaults
            }
            else if (isSqlite)
            {
                entity.Property(static e => e.CreatedAt)
                    .HasDefaultValueSql("datetime('now')");
            }
            else
            {
                // SQL Server
                entity.Property(static e => e.CreatedAt)
                    .HasDefaultValueSql("GETUTCDATE()");
            }
        });

        modelBuilder.Entity<AuditExecutionLinkEntity>(e =>
        {
            e.ToTable("AuditExecutionLinks", schema);
            e.HasKey(x => new { x.Channel, x.LogicalId });
            e.HasIndex(x => new { x.TenantId, x.ExecutionId });
            e.HasIndex(x => new { x.TenantId, x.TraceId, x.ServerSpanId })
                .HasFilter("[TraceId] IS NOT NULL AND [ServerSpanId] IS NOT NULL");
        });
        modelBuilder.Entity<AuditEnvelopeIdentity>(e =>
        {
            e.ToTable("AuditEnvelopeIdentities", schema);
            e.HasKey(static x => new { x.Channel, x.LogicalId });
            e.HasIndex(static x => x.TenantId);
        });
        modelBuilder.Entity<AuditOutboxOperation>(e =>
        {
            e.ToTable("AuditOutboxOperations", schema);
            e.HasIndex(static x => x.VerifyUntil);
        });
        modelBuilder.Entity<AuditOutboxFailureHandoff>(e =>
        {
            e.ToTable("AuditOutboxFailureHandoffs", schema);
            // A replayed source can fail again; old Delivered cycles must not acknowledge it.
            e.HasIndex(static x => new { x.OutboxRowId, x.FailureCycleId }).IsUnique();
            e.HasOne<AuditOutboxEntity>().WithMany().HasForeignKey(static x => x.OutboxRowId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(static x => new { x.Status, x.NextRetryAt, x.LeaseExpiresAt, x.CreatedAt });
        });
        modelBuilder.Entity<AuditOutboxResolution>(e =>
        {
            e.ToTable("AuditOutboxResolutions", schema);
            e.HasIndex(static x => new { x.OutboxRowId, x.FailureCycleId });
        });

        if (!isSqlite) return;
        // Use the provider's native TEXT timestamp format so consumer-context/raw-SQL
        // outbox inserts remain readable. Producer scheduling timestamps are UTC; normalize
        // writes here too, allowing SQLite to compare/order the mapped strings.
        var converter = new ValueConverter<DateTimeOffset, string>(
            static x => x.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
            static x => DateTimeOffset.Parse(x, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
        foreach (var type in new[]
                 {
                     typeof(AuditExecutionLinkEntity), typeof(AuditEnvelopeIdentity), typeof(AuditOutboxEntity), typeof(AuditOutboxOperation),
                     typeof(AuditOutboxFailureHandoff), typeof(AuditOutboxResolution)
                 })
        foreach (var property in modelBuilder.Entity(type).Metadata.GetProperties())
            if ((Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTimeOffset))
                property.SetValueConverter(converter);
    }
}
