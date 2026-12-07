using SIL.Harmony.Config;
using SIL.Harmony.Db;

namespace SIL.Harmony.Changes;

/// <param name="Depth">how many emits lie between the authored change and this one, not counting the delete cascade's</param>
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
        return OrderedByEntityId(_snapshots.WhereTypeName(jsonTypeName, includeDeleted))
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
    private readonly List<EmittedChange> _emitted = [];

    /// <summary>index in <see cref="_emitted"/> of the next change replay takes</summary>
    private int _nextEmitted;

    /// <summary>
    /// How many emits lie between the authored change and the change applying now: 0 for the authored change itself.
    /// Replay sets it before it applies each change.
    /// </summary>
    internal int ApplyingDepth { get; set; }

    /// <summary>Queues the change for replay to apply once the change applying now is done.</summary>
    public void Emit(IChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        // The delete cascade is as deep as the tree it deletes, and it ends on its own: an entity is deleted once.
        // It doesn't count towards the depth cap, which is there for an app's change that emits without end.
        var depth = change is RemoveReferenceChange ? ApplyingDepth : ApplyingDepth + 1;
        _emitted.Add(new EmittedChange(change, depth));
    }

    /// <summary>a position in the queue, for <see cref="DiscardEmittedSince"/></summary>
    internal int EmittedMark => _emitted.Count;

    /// <summary>drops what was emitted after <paramref name="mark"/> was read, by a change replay then rejected</summary>
    internal void DiscardEmittedSince(int mark) => _emitted.RemoveRange(mark, _emitted.Count - mark);

    internal bool TryTakeEmitted(out EmittedChange emitted)
    {
        if (_nextEmitted < _emitted.Count)
        {
            emitted = _emitted[_nextEmitted++];
            return true;
        }

        // only an empty queue is compacted, so a mark stays valid while the change it was read for applies
        _emitted.Clear();
        _nextEmitted = 0;
        emitted = default;
        return false;
    }
}
