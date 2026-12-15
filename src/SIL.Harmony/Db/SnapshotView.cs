using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace SIL.Harmony.Db;

internal interface ISnapshotView
{
    ValueTask<ObjectSnapshot?> GetAsync(Guid entityId);
    /// <param name="candidates">entities that include every match, which lets a database view skip the rest cheaply</param>
    IAsyncEnumerable<ObjectSnapshot> Where(Expression<Func<ObjectSnapshot, bool>> predicate, CandidateFilter? candidates = null);
    /// <summary>every entity's snapshot; enumerating it preloads the whole view</summary>
    IAsyncEnumerable<ObjectSnapshot> All();
    /// <summary>fetches these entities in one query so later <see cref="GetAsync"/> calls don't each hit the database</summary>
    Task PreloadAsync(IReadOnlyCollection<Guid> entityIds);
    /// <summary>fetches every entity in one query, so every later read is a cache hit</summary>
    Task PreloadAllAsync();
    /// <summary>
    /// fetches the snapshots referencing any of these entities in one query, so later <see cref="WhereReferences"/>
    /// calls for them don't each hit the database
    /// </summary>
    Task PreloadReferrersAsync(IReadOnlyCollection<Guid> referencedIds);

    /// <summary>snapshots whose entity holds a reference to <paramref name="entityId"/></summary>
    IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted) =>
        Where(s => (includeDeleted || !s.EntityIsDeleted) && s.References.Contains(entityId),
            CandidateFilter.References(entityId));

    /// <param name="typeName">the type's JSON name, as stored in <see cref="ObjectSnapshot.TypeName"/></param>
    IAsyncEnumerable<ObjectSnapshot> WhereTypeName(string typeName, bool includeDeleted) =>
        Where(s => (includeDeleted || !s.EntityIsDeleted) && s.TypeName == typeName,
            CandidateFilter.TypeName(typeName));
}

/// <summary>
/// Narrows <see cref="DbSnapshotView.CurrentSnapshotsQuery"/> before it picks each entity's newest snapshot. That
/// grouping is the expensive part, and SQLite won't push an outer filter into it.
/// </summary>
internal sealed class CandidateFilter
{
    private const string ValuePlaceholder = DbSnapshotView.CandidateValuePlaceholder;

    /// <summary>keeps whole entities by "s"."EntityId", with <see cref="DbSnapshotView.CandidateValuePlaceholder"/> for <see cref="Value"/></summary>
    public string Sql { get; }
    public object Value { get; }

    /// <param name="entityIdsSql">
    /// A subquery of entity ids. Whole entities only: a condition on single snapshot rows would make the grouping pick
    /// the newest matching row instead of the newest snapshot.
    /// </param>
    private CandidateFilter(string entityIdsSql, object value)
    {
        Sql = $"\"s\".\"EntityId\" IN ({entityIdsSql})";
        Value = value;
    }

    /// <summary>entities with any snapshot whose references contain the id, found through IX_SnapshotReferences_ReferencedId_SnapshotId</summary>
    public static CandidateFilter References(Guid entityId) =>
        new($"SELECT \"rs\".\"EntityId\" FROM \"SnapshotReferences\" AS \"r\" INNER JOIN \"Snapshots\" AS \"rs\" ON \"rs\".\"Id\" = \"r\".\"SnapshotId\" WHERE \"r\".\"ReferencedId\" = {ValuePlaceholder}",
            entityId);

    //bound as one JSON parameter, as in EntityIds
    public static CandidateFilter ReferencesAny(IReadOnlyCollection<Guid> entityIds) =>
        new($"SELECT \"rs\".\"EntityId\" FROM \"SnapshotReferences\" AS \"r\" INNER JOIN \"Snapshots\" AS \"rs\" ON \"rs\".\"Id\" = \"r\".\"SnapshotId\" WHERE \"r\".\"ReferencedId\" IN (SELECT \"value\" FROM json_each({ValuePlaceholder}))",
            entityIds.ToArray());

    public static CandidateFilter TypeName(string typeName) => AnySnapshot($"\"TypeName\" = {ValuePlaceholder}", typeName);

    //bound as one JSON parameter; EF 10+ would otherwise emit one parameter per id and overflow SQLite's limit
    public static CandidateFilter EntityIds(IReadOnlyCollection<Guid> entityIds) =>
        new($"SELECT \"value\" FROM json_each({ValuePlaceholder})", entityIds.ToArray());

    private static CandidateFilter AnySnapshot(string snapshotCondition, object value) =>
        new($"SELECT \"EntityId\" FROM \"Snapshots\" WHERE {snapshotCondition}", value);
}

/// <summary>the view before the first commit</summary>
internal sealed class EmptySnapshotView : ISnapshotView
{
    public static readonly EmptySnapshotView Instance = new();

    private EmptySnapshotView()
    {
    }

    public ValueTask<ObjectSnapshot?> GetAsync(Guid entityId) => ValueTask.FromResult<ObjectSnapshot?>(null);

    public IAsyncEnumerable<ObjectSnapshot> Where(Expression<Func<ObjectSnapshot, bool>> predicate, CandidateFilter? candidates = null) =>
        AsyncEnumerable.Empty<ObjectSnapshot>();

    public IAsyncEnumerable<ObjectSnapshot> All() => AsyncEnumerable.Empty<ObjectSnapshot>();

    public Task PreloadAsync(IReadOnlyCollection<Guid> entityIds) => Task.CompletedTask;

    public Task PreloadAllAsync() => Task.CompletedTask;

    public Task PreloadReferrersAsync(IReadOnlyCollection<Guid> referencedIds) => Task.CompletedTask;
}

/// <param name="upToInclusive">null means the current table</param>
internal sealed class DbSnapshotView(ICrdtDbContext dbContext, Commit? upToInclusive) : ISnapshotView
{
    /// <summary>a null value is an entity known to have no snapshot</summary>
    private readonly Dictionary<Guid, ObjectSnapshot?> _cache = [];
    /// <summary>set once <see cref="PreloadAllAsync"/> has run: from then on anything missing from <see cref="_cache"/> does not exist</summary>
    private bool _complete;
    /// <summary>the snapshots referencing each id <see cref="PreloadReferrersAsync"/> fetched for, deleted ones included</summary>
    private readonly Dictionary<Guid, List<ObjectSnapshot>> _referrers = [];

    /// <summary>the format item <see cref="CurrentSnapshotsQuery"/> binds <see cref="CandidateFilter.Value"/> to</summary>
    internal const string CandidateValuePlaceholder = "{3}";

    public async ValueTask<ObjectSnapshot?> GetAsync(Guid entityId)
    {
        if (_cache.TryGetValue(entityId, out var snapshot)) return snapshot;
        if (_complete) return null;
        var query = dbContext.Snapshots.AsNoTracking();
        if (upToInclusive is not null)
            query = query.WhereBefore(upToInclusive, inclusive: true);
        snapshot = await query
            .Include(s => s.Commit)
            .DefaultOrder()
            .LastOrDefaultAsync(s => s.EntityId == entityId);
        _cache[entityId] = snapshot;
        return snapshot;
    }

    public async IAsyncEnumerable<ObjectSnapshot> Where(Expression<Func<ObjectSnapshot, bool>> predicate,
        CandidateFilter? candidates = null)
    {
        if (_complete)
        {
            var matches = predicate.Compile();
            foreach (var snapshot in _cache.Values)
            {
                if (snapshot is not null && matches(snapshot)) yield return snapshot;
            }

            yield break;
        }

        await foreach (var snapshot in CurrentSnapshotsQuery(dbContext, upToInclusive, candidates).Where(predicate)
            .Include(s => s.Commit).AsAsyncEnumerable())
        {
            yield return snapshot;
        }
    }

    public IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted)
    {
        if (!_complete && _referrers.TryGetValue(entityId, out var referrers))
            return referrers.Where(s => includeDeleted || !s.EntityIsDeleted).ToAsyncEnumerable();
        return Where(s => (includeDeleted || !s.EntityIsDeleted) && s.References.Contains(entityId),
            CandidateFilter.References(entityId));
    }

    public async IAsyncEnumerable<ObjectSnapshot> All()
    {
        await PreloadAllAsync();
        foreach (var snapshot in _cache.Values)
        {
            if (snapshot is not null) yield return snapshot;
        }
    }

    public async Task PreloadAllAsync()
    {
        if (_complete) return;
        await foreach (var snapshot in CurrentSnapshotsQuery(dbContext, upToInclusive).Include(s => s.Commit).AsAsyncEnumerable())
        {
            _cache[snapshot.EntityId] = snapshot;
        }

        _complete = true;
    }

    public async Task PreloadAsync(IReadOnlyCollection<Guid> entityIds)
    {
        if (_complete || entityIds.Count == 0) return;
        var found = await CurrentSnapshotsQuery(dbContext, upToInclusive, CandidateFilter.EntityIds(entityIds))
            .Include(s => s.Commit)
            .ToDictionaryAsync(s => s.EntityId);
        foreach (var entityId in entityIds)
        {
            _cache[entityId] = found.GetValueOrDefault(entityId);
        }
    }

    public async Task PreloadReferrersAsync(IReadOnlyCollection<Guid> referencedIds)
    {
        if (_complete) return;
        var wanted = referencedIds.Where(id => !_referrers.ContainsKey(id)).ToHashSet();
        if (wanted.Count == 0) return;
        foreach (var id in wanted) _referrers[id] = [];
        await foreach (var found in CurrentSnapshotsQuery(dbContext, upToInclusive, CandidateFilter.ReferencesAny(wanted))
            .Include(s => s.Commit).AsAsyncEnumerable())
        {
            //an entity already read keeps the instance callers have seen
            if (!_cache.TryGetValue(found.EntityId, out var snapshot) || snapshot is null)
                _cache[found.EntityId] = snapshot = found;
            foreach (var referencedId in snapshot.References.Distinct())
            {
                if (wanted.Contains(referencedId)) _referrers[referencedId].Add(snapshot);
            }
        }
    }

    internal static IQueryable<ObjectSnapshot> CurrentSnapshotsQuery(ICrdtDbContext dbContext, Commit? upToInclusive,
        CandidateFilter? candidates = null)
    {
        var ignoreAfterDate = upToInclusive?.HybridDateTime.DateTime.UtcDateTime;
        var ignoreAfterCounter = upToInclusive?.HybridDateTime.Counter;
        var ignoreAfterCommitId = upToInclusive?.Id;
        // Newest snapshot per entity in a single grouped pass (SQLite only, not valid on Postgres).
        // Scanning via IX_Snapshots_EntityId arrives pre-grouped and max() streams, so nothing sorts.
        // With exactly one max(), SQLite returns the bare "s".* columns from the row that produced it
        // (https://sqlite.org/lang_select.html#bareagg). The commit order (DateTime, Counter, Id) is
        // packed into one sortable text key (Counter zero-padded to cover the long range); the trailing
        // max(...) column is unmapped and ignored by EF.
        // The separator '!' (0x21) has to sort below '.' and every digit: SQLite trims trailing zeros off the datetime, so
        // "00:00:00" vs "00:00:00.5" is decided by the separator.
        // Format items, not named parameters: EF binds each argument through its type mapping, which is what stores a
        // Guid as the text the columns hold. Each argument is bound once however often its item appears.
        const string date = "{0}", counter = "{1}", commitId = "{2}";
        var sql = $$"""
             SELECT "s".*,
                    max("c"."DateTime" || '!' || printf('%020d', "c"."Counter") || '!' || "c"."Id")
             FROM "Snapshots" AS "s"
                      INNER JOIN "Commits" AS "c" ON "s"."CommitId" = "c"."Id"
             WHERE ({{date}} IS NULL
                OR ("c"."DateTime" < {{date}} OR ("c"."DateTime" = {{date}} AND "c"."Counter" < {{counter}}) OR
                    ("c"."DateTime" = {{date}} AND "c"."Counter" = {{counter}} AND "c"."Id" < {{commitId}}) OR "c"."Id" = {{commitId}}))
               {{(candidates is null ? "" : "AND " + candidates.Sql)}}
             GROUP BY "s"."EntityId"
             """;
        object?[] args = candidates is null
            ? [ignoreAfterDate, ignoreAfterCounter, ignoreAfterCommitId]
            : [ignoreAfterDate, ignoreAfterCounter, ignoreAfterCommitId, candidates.Value];
        return dbContext.Set<ObjectSnapshot>().FromSql(FormattableStringFactory.Create(sql, args)).AsNoTracking();
    }
}
