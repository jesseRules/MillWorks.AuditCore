using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Interceptors;

namespace MillWorks.AuditCore.EntityFramework.Data;

/// <summary>Owns local handoff and recovery only on a separately provisioned SQL Server source.</summary>
public sealed class AuditSourceDbContext(DbContextOptions<AuditSourceDbContext> options) : AuditCustodyDbContext(options)
{
    public const string HistoryTable = "__AuditSourceMigrationsHistory";
    private const string Schema = "audit";

    public static DbContextOptions<AuditSourceDbContext> SqlServerOptions(string connectionString) =>
        new DbContextOptionsBuilder<AuditSourceDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable(HistoryTable, Schema)).Options;

    protected override void OnConfiguring(DbContextOptionsBuilder builder)
    {
        var relational = RelationalOptionsExtension.Extract(builder.Options);
        if (relational.GetType().Assembly != typeof(SqlServerDbContextOptionsExtensions).Assembly ||
            relational.MigrationsHistoryTableName != HistoryTable || relational.MigrationsHistoryTableSchema != Schema)
            throw new InvalidOperationException("Use the dedicated SQL Server audit source migration history.");
        builder.AddInterceptors(new AppendOnlyInterceptor());
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        ConfigureCustody(modelBuilder, Schema, isSqlite: false, isInMemory: false);
        const string channel = "[Channel] COLLATE Latin1_General_100_BIN2 = N'outbox' AND DATALENGTH([Channel]) = 12";
        modelBuilder.Entity<AuditEnvelopeIdentity>().ToTable(t =>
            t.HasCheckConstraint("CK_AuditEnvelopeIdentities_SourceChannel", channel));
        modelBuilder.Entity<AuditExecutionLinkEntity>().ToTable(t =>
            t.HasCheckConstraint("CK_AuditExecutionLinks_SourceChannel", channel));
    }
}
