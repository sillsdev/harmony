namespace SIL.Harmony.Db;

/// <summary>
/// One entry of <see cref="ObjectSnapshot.References"/>, kept as a row so finding the snapshots that reference an
/// entity is an index lookup rather than a scan of every snapshot's JSON array. Written with its snapshot and deleted
/// with it by cascade.
/// </summary>
public class SnapshotReference
{
    /// <summary>
    /// Fills the table from the snapshots already stored. Run it with <c>migrationBuilder.Sql</c> in the migration that
    /// creates the table; until then, deletes miss the references of every older snapshot. SQLite only.
    /// </summary>
    public const string BackfillSql = """
        INSERT OR IGNORE INTO "SnapshotReferences" ("SnapshotId", "ReferencedId")
        SELECT "s"."Id", "r"."value" FROM "Snapshots" AS "s", json_each("s"."References") AS "r"
        """;

    public required Guid SnapshotId { get; init; }
    public required Guid ReferencedId { get; init; }

    internal static IEnumerable<SnapshotReference> For(ObjectSnapshot snapshot) =>
        snapshot.References.Distinct().Select(referencedId => new SnapshotReference
        {
            SnapshotId = snapshot.Id,
            ReferencedId = referencedId
        });
}
