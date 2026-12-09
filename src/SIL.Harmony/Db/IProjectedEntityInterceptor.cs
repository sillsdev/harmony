namespace SIL.Harmony.Db;

public enum ProjectedChangeKind
{
    Upsert,
    Delete
}

public interface IProjectedEntityInterceptor
{
    ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch);
}

public sealed class ProjectedEntityBatch
{
    public required ICrdtDbContext DbContext { get; init; }
    public required IReadOnlyList<ProjectedEntityChange> Changes { get; init; }

    /// <summary>
    /// True when the projected tables were emptied and this batch refilled them, so they now hold exactly its upserts
    /// (possibly nothing). Data derived from the tables can be rebuilt from them instead of updated per change.
    /// </summary>
    public bool IsFullRebuild { get; init; }
}

public sealed class ProjectedEntityChange
{
    public required object Entity { get; init; }
    public required Guid EntityId { get; init; }
    public required Type ClrType { get; init; }
    public required ProjectedChangeKind Kind { get; init; }
    public required ObjectSnapshot Snapshot { get; init; }

    /// <summary>
    /// What the projected tables held for this entity before the batch, even when an out-of-order commit rewound the replay.
    /// Null if it didn't exist, was deleted or was another type. Always null when <see cref="ProjectedEntityBatch.IsFullRebuild"/> is true.
    /// A snapshot copy like <see cref="Entity"/>: its navigation properties can hold stale copies.
    /// </summary>
    public object? Previous { get; init; }
}
