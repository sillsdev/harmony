namespace SIL.Harmony.Changes;

/// <summary>
/// The dynamic change Harmony's delete cascade emits to each entity that references a deleted one: it calls
/// <see cref="IObjectBase.RemoveReference"/>, which clears the reference or deletes the entity, as the entity decides.
/// Never authored or stored, so it has no <c>$type</c> name.
/// </summary>
/// <param name="entityId">the entity holding the reference</param>
internal sealed class RemoveReferenceChange(Guid entityId, Guid deletedEntityId) : IChange
{
    public Guid EntityId { get; set; } = entityId;

    /// <summary>applies to an entity of any type</summary>
    public Type? EntityType => null;

    public ValueTask ApplyChange(IObjectBase entity, IChangeContext context)
    {
        entity.RemoveReference(deletedEntityId, context.Commit);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IObjectBase> NewEntity(Commit commit, IChangeContext context) =>
        throw new NotSupportedException($"{nameof(RemoveReferenceChange)} only edits an existing entity");

    public bool SupportsApplyChange() => true;

    public bool SupportsNewEntity() => false;
}
