using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Helpers;

/// <summary>an entity's newest snapshot</summary>
/// <param name="Commit">position of the snapshot's commit in commit order, starting at 1</param>
public record LatestSnapshot(Guid EntityId, string TypeName, int Commit, bool IsRoot, bool Deleted, object Entity);

/// <summary>
/// What a replay leaves behind in the sample model: each entity's newest snapshot and the rows of the projected tables,
/// both ordered by entity id.
/// </summary>
public record ReplayState(LatestSnapshot[] Snapshots, Word[] Words, Definition[] Definitions, Example[] Examples, Tag[] Tags, WordTag[] WordTags)
{
    /// <param name="projectedTables">false for a model that has none, which leaves the row lists empty</param>
    public static async Task<ReplayState> Capture(DataModelTestBase model, bool projectedTables = true)
    {
        var ct = TestContext.Current.CancellationToken;
        var db = model.DbContext;
        db.ChangeTracker.Clear();
        var commitIds = await db.Commits.AsNoTracking().DefaultOrder().Select(c => c.Id).ToListAsync(ct);
        var snapshots = await db.Snapshots.AsNoTracking().Include(s => s.Commit).ToArrayAsync(ct);
        var latest = snapshots
            .GroupBy(s => s.EntityId)
            .Select(g => g.MaxBy(s => s.Commit.CompareKey)!)
            .OrderBy(s => s.EntityId)
            .Select(s => new LatestSnapshot(s.EntityId, s.TypeName, commitIds.IndexOf(s.CommitId) + 1, s.IsRoot, s.EntityIsDeleted, s.Entity.DbObject))
            .ToArray();
        if (!projectedTables) return new ReplayState(latest, [], [], [], [], []);
        return new ReplayState(latest,
            await Rows<Word>(db, w => w.Id),
            await Rows<Definition>(db, d => d.Id),
            await Rows<Example>(db, e => e.Id),
            await Rows<Tag>(db, t => t.Id),
            await Rows<WordTag>(db, t => t.Id));
    }

    private static async Task<T[]> Rows<T>(DbContext db, Func<T, Guid> id) where T : class
    {
        var rows = await db.Set<T>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        return [.. rows.OrderBy(id)];
    }

    internal string ToJson(DataModelTestBase model) => JsonSerializer.Serialize(this, model.CrdtConfig.JsonSerializerOptions);
}

public static class ReplayStateExtensions
{
    /// <summary>
    /// The invariant every replay has to keep: the snapshots and projected tables written incrementally equal what
    /// <see cref="DataModel.RegenerateSnapshots"/> builds from the whole history.
    /// </summary>
    /// <returns>the state, which regenerating did not change</returns>
    public static async Task<ReplayState> AssertMatchesRegeneration(this DataModelTestBase model, bool projectedTables = true)
    {
        var incremental = await ReplayState.Capture(model, projectedTables);
        await model.DataModel.RegenerateSnapshots();
        var regenerated = await ReplayState.Capture(model, projectedTables);
        regenerated.ToJson(model).Should().Be(incremental.ToJson(model));
        return incremental;
    }
}
