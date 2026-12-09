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
    /// The state the projected tables held before this batch, even when an out-of-order commit made the replay resume
    /// from an earlier checkpoint. Null when the entity didn't exist, was deleted, or was another type.
    /// Always null when the batch replays all of history (e.g. a regenerate), which first empties the projected tables;
    /// an entity that replay no longer produces gets no change at all.
    /// Like <see cref="Entity"/>, this is the snapshot's copy: read its own scalar and foreign-key properties,
    /// not its navigation properties, which can hold stale copies of related entities.
    /// </summary>
    public object? Previous { get; init; }
}
