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
    /// Entities whose referrers will probably be looked up. A view may fetch them together with the next lookup it
    /// can't answer, instead of one query per lookup. Only a hint: the results are the same either way.
    /// </summary>
    void ExpectReferenceLookups(IEnumerable<Guid> entityIds)
    {
    }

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

    /// <summary>
    /// Entities with any snapshot whose references contain the id. The JSON array holds each id as EF writes a Guid,
    /// which is how EF binds the parameter, so the text match finds every snapshot json_each would.
    /// </summary>
    public static CandidateFilter References(Guid entityId) =>
        AnySnapshot($"\"References\" <> '[]' AND instr(\"References\", {ValuePlaceholder}) > 0", entityId);

    /// <summary>
    /// Entities with any snapshot whose references contain one of the ids, in one pass over the index. Parsing each
    /// row's references costs about as much as 7 text matches, so fewer ids are matched as text.
    /// </summary>
    public static CandidateFilter ReferencesAny(IReadOnlyCollection<Guid> entityIds)
    {
        if (entityIds.Count <= 6)
        {
            //SQLite evaluates json_extract on the parameter once, not per row
            var matches = string.Join(" OR ", Enumerable.Range(0, entityIds.Count)
                .Select(i => $"instr(\"References\", json_extract({ValuePlaceholder}, '$[{i}]')) > 0"));
            return AnySnapshot($"\"References\" <> '[]' AND ({matches})", entityIds.ToArray());
        }

        return new($"""
                    SELECT "rs"."EntityId" FROM "Snapshots" AS "rs", json_each("rs"."References") AS "r"
                    WHERE "rs"."References" <> '[]' AND "r"."value" IN (SELECT "value" FROM json_each({ValuePlaceholder}))
                    """, entityIds.ToArray());
    }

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
}

/// <param name="upToInclusive">null means the current table</param>
internal sealed class DbSnapshotView(ICrdtDbContext dbContext, Commit? upToInclusive) : ISnapshotView
{
    /// <summary>a null value is an entity known to have no snapshot</summary>
    private readonly Dictionary<Guid, ObjectSnapshot?> _cache = [];
    /// <summary>set once <see cref="PreloadAllAsync"/> has run: from then on anything missing from <see cref="_cache"/> does not exist</summary>
    private bool _complete;
    /// <summary>for each id looked up, the newest snapshots that reference it</summary>
    private readonly Dictionary<Guid, List<ObjectSnapshot>> _referrers = [];
    private readonly HashSet<Guid> _expectedReferenceLookups = [];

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

    public void ExpectReferenceLookups(IEnumerable<Guid> entityIds)
    {
        if (_complete) return;
        foreach (var entityId in entityIds)
        {
            if (!_referrers.ContainsKey(entityId)) _expectedReferenceLookups.Add(entityId);
        }
    }

    public async IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted)
    {
        if (_complete)
        {
            await foreach (var snapshot in Where(s => (includeDeleted || !s.EntityIsDeleted) && s.References.Contains(entityId)))
            {
                yield return snapshot;
            }

            yield break;
        }

        if (!_referrers.TryGetValue(entityId, out var referrers))
        {
            await LoadReferrers(entityId);
            referrers = _referrers[entityId];
        }

        foreach (var snapshot in referrers)
        {
            if (includeDeleted || !snapshot.EntityIsDeleted) yield return snapshot;
        }
    }

    /// <summary>
    /// Looks up the referrers of <paramref name="entityId"/> and of every expected lookup in one query. The candidate
    /// filter matches any snapshot, so the referrers are decided from each entity's newest snapshot, as
    /// <see cref="ISnapshotView.WhereReferences"/> does. A single id keeps the cheaper text match.
    /// </summary>
    private async Task LoadReferrers(Guid entityId)
    {
        var wasExpected = _expectedReferenceLookups.Contains(entityId);
        var found = new Dictionary<Guid, List<ObjectSnapshot>>(_expectedReferenceLookups.Select(id => KeyValuePair.Create(id, new List<ObjectSnapshot>())));
        found.TryAdd(entityId, []);
        var ids = found.Keys.ToArray();
        var filter = ids.Length == 1 ? CandidateFilter.References(entityId) : CandidateFilter.ReferencesAny(ids);
        //the newest snapshot is filtered in SQL, so one that no longer references any id is never deserialized
        var query = CurrentSnapshotsQuery(dbContext, upToInclusive, filter)
            .Where(s => s.References.Any(r => EF.Parameter(ids).Contains(r)));
        await foreach (var snapshot in query.Include(s => s.Commit).AsAsyncEnumerable())
        {
            _cache.TryAdd(snapshot.EntityId, snapshot);
            foreach (var reference in snapshot.References.Distinct())
            {
                if (found.TryGetValue(reference, out var referrers)) referrers.Add(snapshot);
            }
        }

        //only once the query completed: a failure must not leave the ids looking like they have no referrers
        _expectedReferenceLookups.Clear();
        foreach (var (id, referrers) in found) _referrers[id] = referrers;
        // a delete cascade looks up the referrers of the referrers it deletes, a level at a time; a lookup nobody
        // expected isn't part of one
        ExpectReferenceLookups(found.Where(f => wasExpected || f.Key != entityId).SelectMany(f => f.Value.Select(s => s.EntityId)));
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
