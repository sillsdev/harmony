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
}

public sealed class ProjectedEntityChange
{
    public required object Entity { get; init; }
    public required Guid EntityId { get; init; }
    public required Type ClrType { get; init; }
    public required ProjectedChangeKind Kind { get; init; }
    public required ObjectSnapshot Snapshot { get; init; }

    /// <summary>
    /// The entity as projected before this batch: null when it didn't exist, was deleted, or was another type.
    /// Not where the replay resumed from, so a commit that arrives out of order and rewinds history still sees what
    /// the projected tables held.
    /// Always null when the batch replays all of history (e.g. a regenerate), which first empties the projected tables;
    /// an entity that replay no longer produces gets no change at all.
    /// </summary>
    public object? Previous { get; init; }
}
