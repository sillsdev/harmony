using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;

namespace SIL.Harmony;

/// <summary>
/// How strictly a replay treats a change whose entity id already belongs to another type.
/// Only commits authored on this client are strict: the author can still fix the bug, and the surrounding
/// transaction rolls back. Commits arriving by sync, or replayed from history, are already shared,
/// so they are applied leniently (the change is skipped) rather than poisoning every client's replay.
/// A replay window usually contains older commits beside the new ones, which is why policy is per commit.
/// The default value is lenient.
/// </summary>
internal readonly record struct ReplayPolicy(IReadOnlySet<Guid>? StrictCommitIds)
{
    public static ReplayPolicy Lenient => default;

    /// <summary>Strict for <paramref name="authoredCommits"/>, lenient for every other commit in the window.</summary>
    public static ReplayPolicy StrictFor(IEnumerable<Commit> authoredCommits) =>
        new(authoredCommits.Select(c => c.Id).ToHashSet());

    public bool IsStrict(Guid commitId) => StrictCommitIds?.Contains(commitId) ?? false;
}

/// <summary>
/// Replays commits into snapshots, creating a <see cref="SnapshotWorker"/> per replay.
/// Callers of the persisting methods hold the repository lock and a transaction.
/// </summary>
internal class SnapshotReplay(IOptions<HarmonyConfig> config, ILogger<SnapshotWorker> logger)
{
    private HarmonyConfig Config => config.Value;

    /// <inheritdoc cref="SnapshotWorker.ReplayCommits"/>
    public Task<ISnapshotView> ReplayCommits(ISnapshotView baseline, SortedSet<Commit> commits)
    {
        return SnapshotWorker.ReplayCommits(baseline, commits, Config, logger);
    }

    /// <summary>
    /// Rebuilds every snapshot the window covers by replaying its commits onto the state it resumes from.
    /// A window resuming from nothing rebuilds all of history.
    /// </summary>
    public async Task UpdateSnapshots(CrdtRepository repo, CrdtRepository.ReplayWindow window, ReplayPolicy policy)
    {
        var (checkpoint, commitsToApply) = window;
        if (commitsToApply.Count == 0) return;

        //read before the delete below rewinds them. A replay from nothing skips this: reading every snapshot is slow,
        //and fails after a downgrade on entity types this build doesn't know
        var rewound = checkpoint is not null && repo.ShouldNotifyProjectedChanges()
            ? await repo.CurrentSnapshotsRewoundBy(checkpoint)
            : null;

        ISnapshotView baseline;
        // A database with no checkpoints replays all of history,
        // which is what we want, because it will trigger creating checkpoints
        if (checkpoint is null)
        {
            await repo.DeleteSnapshotsAndProjectedTables();
            //the delete left the table empty, so there's nothing to query
            baseline = EmptySnapshotView.Instance;
        }
        else
        {
            await repo.DeleteSnapshotsAfter(checkpoint.Commit);
            //the current table is the state at the checkpoint, because the delete above just made it so
            baseline = repo.CurrentSnapshotView();
        }

        await PreloadTouched(baseline, commitsToApply);
        var replay = await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(baseline, commitsToApply, Config, logger, policy);
        await repo.AddSnapshots(replay.Snapshots, replay.CheckpointFlags, rewound is null ? null : PreBatchSnapshots(replay, rewound));
    }

    /// <summary>
    /// Each replayed entity's snapshot from before this batch: the current one the rewind deleted if there was one,
    /// otherwise the one in the checkpoint baseline.
    /// </summary>
    private static Dictionary<Guid, ObjectSnapshot?> PreBatchSnapshots(
        SnapshotWorker.ReplayResult replay,
        Dictionary<Guid, ObjectSnapshot> rewound)
    {
        var preBatch = new Dictionary<Guid, ObjectSnapshot?>(replay.BaselineSnapshots);
        foreach (var entityId in replay.BaselineSnapshots.Keys)
        {
            if (rewound.TryGetValue(entityId, out var snapshot)) preBatch[entityId] = snapshot;
        }
        return preBatch;
    }

    /// <summary>Rebuilds every snapshot from all of history.</summary>
    public async Task RegenerateAll(CrdtRepository repo)
    {
        var wholeHistory = await repo.WholeHistory();
        //Replay does nothing without commits, which would leave snapshots with no history behind them in place
        if (wholeHistory.Commits.Count == 0) await repo.DeleteSnapshotsAndProjectedTables();
        else await UpdateSnapshots(repo, wholeHistory, ReplayPolicy.Lenient);
    }

    /// <summary>
    /// One query for every entity the commits touch. Not worth skipping for small batches: a lookup per entity saves
    /// at most ~0.2ms on a single-entity write and is slower from 2 entities up.
    /// </summary>
    public async Task PreloadTouched(ISnapshotView baseline, IEnumerable<Commit> commits)
    {
        var changes = commits.SelectMany(c => c.ChangeEntities).ToArray();
        await baseline.PreloadAsync(changes.Select(ce => ce.EntityId).ToHashSet());
        // Only DeleteChange: a change that edits an entity many others reference would otherwise pull in all of them.
        // A delete by any other change still works, with a lookup of its own.
        baseline.ExpectReferenceLookups(changes.Where(ce => IsDeleteChange(ce.Change)).Select(ce => ce.EntityId));
    }

    private static bool IsDeleteChange(IChange change)
    {
        for (var type = change.GetType(); type is not null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(DeleteChange<>)) return true;
        }

        return false;
    }
}
