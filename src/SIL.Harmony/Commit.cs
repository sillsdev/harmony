using System.Text.Json.Serialization;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;

namespace SIL.Harmony;

public class Commit : CommitBase<IChange>
{
    [JsonConstructor]
    protected Commit(Guid id, HybridDateTime hybridDateTime) : base(id, hybridDateTime)
    {
    }

    internal Commit(Guid id) : base(id)
    {
    }

    internal Commit() : this(Guid.NewGuid())
    {

    }

    [JsonIgnore]
    public List<ObjectSnapshot> Snapshots { get; init; } = [];

    /// <summary>
    /// All entity snapshots are complete as of this commit i.e. it is a safe point to start a replay from.
    /// </summary>
    [JsonIgnore]
    public bool IsSnapshotCheckpoint { get; internal set; }
}
