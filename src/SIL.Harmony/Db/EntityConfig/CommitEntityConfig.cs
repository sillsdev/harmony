using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace SIL.Harmony.Db.EntityConfig;

public class CommitEntityConfig : IEntityTypeConfiguration<Commit>
{
    public void Configure(EntityTypeBuilder<Commit> builder)
    {
        builder.ToTable("Commits");
        builder.HasKey(c => c.Id);
        builder.ComplexProperty(c => c.HybridDateTime,
            hybridEntity =>
            {
                hybridEntity.Property(h => h.DateTime)
                    .HasConversion(
                        d => d.UtcDateTime,
                        //need to use ticks here because the DateTime is stored as UTC, but the db records it as unspecified
                        d => new DateTimeOffset(d.Ticks, TimeSpan.Zero))
                    .HasColumnName("DateTime");
                hybridEntity.Property(h => h.Counter).HasColumnName("Counter");
            });
        // Supports Harmony's DefaultOrder (ASC) directly and DefaultOrderDescending via reverse scan.
        // Both Harmony sorts are uniform-direction, so a single ASC index covers both — SQLite and
        // Postgres reverse-scan it for the descending case.
        // Name, columns and filter match what EFCore.ComplexIndexes created before EF Core 11; changing them
        // gives every existing database a different schema.
        builder.HasIndex(c => new { c.HybridDateTime.DateTime, c.HybridDateTime.Counter, c.Id },
            "IX_Commits_DateTime_Counter_Id");
        // Ordering-only: a leading bool column can't seek, so filter on it instead.
        builder.HasIndex(c => new { c.HybridDateTime.DateTime, c.HybridDateTime.Counter, c.Id },
                "IX_Commits_Checkpoint")
            .HasFilter("\"IsSnapshotCheckpoint\"");
        builder.Property(c => c.Metadata)
            .HasColumnType("jsonb")
            .HasConversion(
                m => JsonSerializer.Serialize(m, (JsonSerializerOptions?)null),
                json => JsonSerializer.Deserialize<CommitMetadata>(json, (JsonSerializerOptions?)null) ?? new()
            );
        builder.HasMany(c => c.ChangeEntities)
            .WithOne()
            .HasForeignKey(c => c.CommitId);
    }
}
