using SIL.Harmony.Config;
using SIL.Harmony.Db;

namespace SIL.Harmony.Changes;

/// <param name="Depth">how many emits lie between the authored change and this one, which is at least 1</param>
internal readonly record struct EmittedChange(IChange Change, int Depth);

internal class ChangeContext : IEmittingChangeContext
{
    private readonly ISnapshotView _snapshots;
    private readonly HarmonyConfig _crdtConfig;

    internal ChangeContext(Commit commit, ISnapshotView snapshots, HarmonyConfig crdtConfig)
    {
        _snapshots = snapshots;
        _crdtConfig = crdtConfig;
        Commit = commit;
    }

    CommitBase IChangeContext.Commit => Commit;
    public Commit Commit { get; }
    public async ValueTask<IObjectSnapshot?> GetSnapshot(Guid entityId) => await _snapshots.GetAsync(entityId);
    public IAsyncEnumerable<object> GetObjectsReferencing(Guid entityId, bool includeDeleted = false)
    {
        return OrderedByEntityId(_snapshots.WhereReferences(entityId, includeDeleted)).Select(s => s.Entity.DbObject);
    }

    public IAsyncEnumerable<T> GetObjectsOfType<T>(string jsonTypeName, bool includeDeleted = false) where T : class
    {
        return OrderedByEntityId(_snapshots.Where(s => (includeDeleted || !s.EntityIsDeleted) && s.TypeName == jsonTypeName))
            .Select(s => s.Entity.DbObject)
            .OfType<T>();
    }

    /// <summary>
    /// A view returns snapshots in whatever order it holds them, which differs between clients: it depends on which
    /// entities came from the checkpoint and which from the commits being replayed. A change that loops over a query
    /// has to see one order everywhere, so the result is sorted here, in memory, where every view passes through.
    /// </summary>
    internal static async IAsyncEnumerable<ObjectSnapshot> OrderedByEntityId(IAsyncEnumerable<ObjectSnapshot> snapshots)
    {
        var all = await snapshots.ToArrayAsync();
        foreach (var snapshot in all.OrderBy(s => s.EntityId))
        {
            yield return snapshot;
        }
    }

    IObjectBase IChangeContext.Adapt(object obj) => _crdtConfig.ObjectTypeListBuilder.Adapt(obj);

    /// <summary>changes emitted so far that replay has not applied yet, oldest first</summary>
    private readonly Queue<EmittedChange> _emitted = [];

    /// <summary>
    /// How many emits lie between the authored change and the change applying now: 0 for the authored change itself.
    /// Replay sets it before it applies each change.
    /// </summary>
    internal int ApplyingDepth { get; set; }

    /// <summary>Queues the change for replay to apply once the change applying now is done.</summary>
    public void Emit(IChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        _emitted.Enqueue(new EmittedChange(change, ApplyingDepth + 1));
    }

    internal bool TryTakeEmitted(out EmittedChange emitted) => _emitted.TryDequeue(out emitted);
}
