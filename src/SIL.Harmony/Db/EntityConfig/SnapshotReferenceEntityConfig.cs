using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace SIL.Harmony.Db.EntityConfig;

public class SnapshotReferenceEntityConfig : IEntityTypeConfiguration<SnapshotReference>
{
    public void Configure(EntityTypeBuilder<SnapshotReference> builder)
    {
        builder.ToTable("SnapshotReferences");
        builder.HasKey(r => new { r.SnapshotId, r.ReferencedId });
        builder.HasIndex(r => new { r.ReferencedId, r.SnapshotId });
        //snapshots are removed with ExecuteDelete, which only the database cascade follows
        builder.HasOne<ObjectSnapshot>()
            .WithMany()
            .HasForeignKey(r => r.SnapshotId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
