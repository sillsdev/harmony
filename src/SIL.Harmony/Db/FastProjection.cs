using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Options;
using SIL.Harmony.Config;

namespace SIL.Harmony.Db;

/// <summary>
/// Projects snapshots into the projected tables. Snapshots are still inserted through EF (unchanged),
/// but the projected tables are populated with hand-written raw SQL
/// `INSERT ... ON CONFLICT(pk) DO UPDATE` (one upsert command per entity row) instead of going
/// through EF's change tracker. Everything the SQL needs (table/column names, primary key, the
/// SnapshotId shadow FK, value converters) is derived from the EF model, so no per-entity code is
/// required.
/// </summary>
/// <param name="Snapshot">where the row's values come from</param>
/// <param name="IsDelete">
/// Remove the entity's row instead of writing it. Usually the snapshot's <see cref="ObjectSnapshot.EntityIsDeleted"/>;
/// it differs for an entity a replay no longer creates, whose row goes although its last known snapshot is a live one.
/// </param>
internal readonly record struct ProjectedWrite(ObjectSnapshot Snapshot, bool IsDelete);

/// <summary>What a rollback to a checkpoint removed.</summary>
/// <param name="EntityIds">every entity that lost a snapshot</param>
/// <param name="RootSnapshots">
/// by entity id, the first snapshot of each entity created after the checkpoint, which therefore has no snapshot left
/// </param>
internal sealed record RolledBackEntities(IReadOnlySet<Guid> EntityIds, IReadOnlyDictionary<Guid, ObjectSnapshot> RootSnapshots)
{
    public static readonly RolledBackEntities None = new(new HashSet<Guid>(), new Dictionary<Guid, ObjectSnapshot>());
}

internal class FastProjection
{
    private readonly HarmonyConfig _crdtConfig;

    public FastProjection(IOptions<HarmonyConfig> crdtConfig)
    {
        _crdtConfig = crdtConfig.Value;
    }

    /// <param name="extraWrites">
    /// rows to write besides those of <paramref name="snapshots"/>, from snapshots that are already saved or gone
    /// </param>
    public async Task AddSnapshotsRawAsync(
        ICrdtDbContext dbContext,
        IReadOnlyCollection<ObjectSnapshot> snapshots,
        Func<IReadOnlyCollection<ProjectedWrite>, ValueTask>? afterProjectedWrite = null,
        IReadOnlyCollection<ProjectedWrite>? extraWrites = null)
    {
        // AddSnapshots is normally called inside a caller-managed transaction; reuse it so the raw
        // SQL runs on the same connection/transaction as the snapshot insert. When called outside a
        // transaction (e.g. direct repository tests) we open and commit our own.
        var ownTransaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync()
            : null;
        try
        {
            // 1. persist the snapshot rows exactly as before
            dbContext.AddRange(snapshots);
            await dbContext.SaveChangesAsync();

            if (_crdtConfig.EnableProjectedTables)
            {
                List<ProjectedWrite> writes =
                [
                    .. LatestPerEntity(snapshots).Values.Select(s => new ProjectedWrite(s, IsDelete: s.EntityIsDeleted)),
                    .. extraWrites ?? [],
                ];
                await ProjectAsync(dbContext, writes);
                if (writes.Count > 0 && afterProjectedWrite is not null)
                {
                    await afterProjectedWrite(writes);
                }
            }

            if (ownTransaction is not null) await ownTransaction.CommitAsync();
        }
        finally
        {
            if (ownTransaction is not null) await ownTransaction.DisposeAsync();
        }
    }

    private static Dictionary<Guid, ObjectSnapshot> LatestPerEntity(
        IReadOnlyCollection<ObjectSnapshot> snapshots)
    {
        var latest = new Dictionary<Guid, ObjectSnapshot>();
        foreach (var snapshot in snapshots)
        {
            if (latest.TryGetValue(snapshot.EntityId, out var existing) &&
                existing.Commit.CompareKey.CompareTo(snapshot.Commit.CompareKey) >= 0)
            {
                continue;
            }
            latest[snapshot.EntityId] = snapshot;
        }
        return latest;
    }

    // The projected-table upserts use SQLite's `INSERT ... ON CONFLICT(pk) DO UPDATE SET col=excluded.col`
    // dialect, so fast projection is only supported on the SQLite provider.
    internal const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    internal static void EnsureSupportedProvider(string? providerName)
    {
        if (providerName == SqliteProviderName) return;
        throw new NotSupportedException(
            $"Fast projection into projected tables is only supported on the SQLite provider " +
            $"('{SqliteProviderName}'), but the configured provider is '{providerName ?? "(none)"}'. " +
            $"Set {nameof(HarmonyConfig)}.{nameof(HarmonyConfig.EnableProjectedTables)} to false to disable projected tables.");
    }

    private async Task ProjectAsync(
        ICrdtDbContext dbContext,
        List<ProjectedWrite> writes)
    {
        if (writes.Count == 0) return;
        EnsureSupportedProvider(dbContext.Database.ProviderName);
        var connection = dbContext.Database.GetDbConnection();
        var transaction = dbContext.Database.CurrentTransaction!.GetDbTransaction();
        var sqlHelper = dbContext.Database.GetService<ISqlGenerationHelper>();

        // 3. group by projected CLR type and order the types so FK parents are written first
        var byType = writes
            .GroupBy(w => w.Snapshot.Entity.DbObject.GetType())
            .ToDictionary(g => g.Key, g => g.ToList());
        var orderedTypes = OrderTypesByDependency(dbContext.Model, byType.Keys);

        var reparented = await ReparentRowsOfDeletedParentsAsync(dbContext, connection, transaction, sqlHelper, byType);

        // deletes before upserts (like the slow path) so a unique value can be freed and re-inserted within the
        // same batch; children before parents (reverse dependency order) to satisfy FK constraints.
        for (var i = orderedTypes.Count - 1; i >= 0; i--)
        {
            var deleted = byType[orderedTypes[i]].Where(w => w.IsDelete).Select(w => w.Snapshot).ToList();
            if (deleted.Count == 0) continue;
            var info = GetTableInfo(dbContext, orderedTypes[i], sqlHelper);
            await DeletePerQueryAsync(connection, transaction, info, deleted);
        }

        // upserts: parents first
        foreach (var type in orderedTypes)
        {
            var live = byType[type].Where(w => !w.IsDelete).Select(w => w.Snapshot).ToList();
            if (live.Count == 0) continue;
            var info = GetTableInfo(dbContext, type, sqlHelper);
            // within a single type's batch, order rows so a row referenced by another row's
            // self-FK (e.g. Word.AntonymId -> Word.Id) is inserted before the referencing row.
            live = OrderRowsBySelfReference(info, live);
            await UpsertPerQueryAsync(connection, transaction, info, live);
        }

        // every parent is written now, so the checks can be immediate again for the rest of the caller's transaction
        if (reparented) await SetDeferForeignKeysAsync(connection, transaction, false);
    }

    /// <summary>
    /// The deletes run before the upserts, so a row that moves away from a parent this batch deletes would still
    /// point at that parent when its row goes. With ON DELETE CASCADE the database then deletes the row and every row
    /// below it, and the upserts only bring back the rows that are in this batch. So such a row gets its foreign
    /// keys written first, which is the only part of it the deletes care about. The rest of the row waits for
    /// the upserts, because a unique value may only be free once the deletes are done.
    /// </summary>
    /// <returns>true when foreign key checks were deferred, because a new parent may not have its row yet</returns>
    private async Task<bool> ReparentRowsOfDeletedParentsAsync(
        ICrdtDbContext dbContext,
        DbConnection connection,
        DbTransaction transaction,
        ISqlGenerationHelper sqlHelper,
        Dictionary<Type, List<ProjectedWrite>> byType)
    {
        var typesWithDeletes = byType.Where(pair => pair.Value.Any(w => w.IsDelete)).Select(pair => pair.Key).ToHashSet();
        if (typesWithDeletes.Count == 0) return false;

        var deferred = false;
        foreach (var (type, typeWrites) in byType)
        {
            var info = GetTableInfo(dbContext, type, sqlHelper);
            if (info.ReparentSql is null || !info.ParentTypes.Overlaps(typesWithDeletes)) continue;
            var live = typeWrites.Where(w => !w.IsDelete).Select(w => w.Snapshot).ToList();
            if (live.Count == 0) continue;
            if (!deferred)
            {
                await SetDeferForeignKeysAsync(connection, transaction, true);
                deferred = true;
            }

            await ExecutePerRowAsync(connection, transaction, info.ReparentSql, [info.PrimaryKey, .. info.ForeignKeyColumns], live);
        }

        return deferred;
    }

    /// <summary>
    /// Deferring moves the check of a foreign key to the commit, while ON DELETE actions still run with their
    /// statement. SQLite also turns it off by itself when the transaction ends.
    /// </summary>
    private static async Task SetDeferForeignKeysAsync(DbConnection connection, DbTransaction transaction, bool defer)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA defer_foreign_keys = {(defer ? "ON" : "OFF")};";
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Topologically orders same-type rows by their self-referencing FK so a referenced row is
    /// upserted before the row that points at it. Cyclic self-references (which cannot be ordered)
    /// are left in their original relative order and may still fail the FK check.
    /// </summary>
    private static List<ObjectSnapshot> OrderRowsBySelfReference(ProjectedTableInfo info, List<ObjectSnapshot> rows)
    {
        if (info.SelfReferenceProperties.Count == 0 || rows.Count < 2) return rows;

        var byKey = new Dictionary<object, ObjectSnapshot>(rows.Count);
        foreach (var row in rows)
        {
            var key = GetClrValue(info.PrimaryKey.Property, row.Entity.DbObject);
            if (key is not null) byKey[key] = row;
        }

        var ordered = new List<ObjectSnapshot>(rows.Count);
        var visited = new HashSet<ObjectSnapshot>();

        void Visit(ObjectSnapshot row)
        {
            if (!visited.Add(row)) return; // also breaks self-reference cycles
            var dbObject = row.Entity.DbObject;
            foreach (var selfRef in info.SelfReferenceProperties)
            {
                var reference = GetClrValue(selfRef, dbObject);
                if (reference is null) continue;
                if (byKey.TryGetValue(reference, out var principal) && !ReferenceEquals(principal, row))
                    Visit(principal);
            }
            ordered.Add(row);
        }

        foreach (var row in rows) Visit(row);
        return ordered;
    }

    private static Task UpsertPerQueryAsync(
        DbConnection connection, DbTransaction transaction, ProjectedTableInfo info, List<ObjectSnapshot> rows)
    {
        return ExecutePerRowAsync(connection, transaction, info.InsertSql, info.Columns, rows);
    }

    /// <summary>runs <paramref name="sql"/> once per row, with parameter @p0, @p1... for each of <paramref name="columns"/></summary>
    private static async Task ExecutePerRowAsync(
        DbConnection connection, DbTransaction transaction, string sql, IReadOnlyList<ColumnInfo> columns, List<ObjectSnapshot> rows)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var parameters = new DbParameter[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var p = command.CreateParameter();
            p.ParameterName = "@p" + i;
            command.Parameters.Add(p);
            parameters[i] = p;
        }
        command.Prepare();

        foreach (var snapshot in rows)
        {
            var dbObject = snapshot.Entity.DbObject;
            for (var i = 0; i < columns.Count; i++)
            {
                parameters[i].Value = ToParameterValue(GetProviderValue(columns[i], snapshot, dbObject));
            }
            await command.ExecuteNonQueryAsync();
        }
    }

    private static Task DeletePerQueryAsync(
        DbConnection connection, DbTransaction transaction, ProjectedTableInfo info, List<ObjectSnapshot> rows)
    {
        return ExecutePerRowAsync(connection, transaction, info.DeleteSql, [info.PrimaryKey], rows);
    }

    private static object? GetProviderValue(ColumnInfo column, ObjectSnapshot snapshot, object dbObject)
    {
        if (column.IsShadowSnapshotId) return snapshot.Id;
        var raw = GetClrValue(column.Property, dbObject);
        return column.Converter is null ? raw : column.Converter.ConvertToProvider(raw);
    }

    private static object? GetClrValue(IProperty property, object dbObject)
        => property.PropertyInfo is { } pi ? pi.GetValue(dbObject) : property.FieldInfo?.GetValue(dbObject);

    private static object ToParameterValue(object? value) => value ?? DBNull.Value;

    // ---- model metadata ---------------------------------------------------------------------

    private ProjectedTableInfo GetTableInfo(ICrdtDbContext dbContext, Type clrType, ISqlGenerationHelper sqlHelper)
    {
        return _crdtConfig.ProjectedTableInfoCache.GetOrAdd(
            (dbContext.Model, clrType),
            key => BuildTableInfo(dbContext, key.Type, sqlHelper));
    }

    private static ProjectedTableInfo BuildTableInfo(ICrdtDbContext dbContext, Type clrType, ISqlGenerationHelper sqlHelper)
    {
        var entityType = dbContext.Model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"No EF entity type found for projected type {clrType.Name}");
        // FastProjection sources every column value from the projected CLR instance, so it cannot
        // reproduce EF's write semantics for TPH inheritance / discriminator columns. Reject them
        // up front rather than silently writing wrong or null values.
        if (entityType.BaseType is not null
            || entityType.GetDerivedTypes().Any()
            || entityType.FindDiscriminatorProperty() is not null)
            throw new NotSupportedException(
                $"Fast projection does not support TPH inheritance or discriminator columns for projected type {clrType.Name}.");
        var tableName = entityType.GetTableName()
            ?? throw new InvalidOperationException($"No table name found for projected type {clrType.Name}");
        var schema = entityType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);
        var pkPropertyNames = (entityType.FindPrimaryKey()?.Properties
                ?? throw new InvalidOperationException($"No primary key found for projected type {clrType.Name}"))
            .Select(p => p.Name)
            .ToHashSet();

        var columns = new List<ColumnInfo>();
        foreach (var property in entityType.GetProperties())
        {
            var columnName = property.GetColumnName(storeObject);
            if (columnName is null) continue; // not mapped to this table
            var isShadowSnapshotId = property.Name == ObjectSnapshot.ShadowRefName;
            // Any shadow property other than the SnapshotId FK has no CLR value to source from the
            // projected instance, so it would silently project as null. Reject rather than corrupt.
            if (!isShadowSnapshotId && property.IsShadowProperty())
                throw new NotSupportedException(
                    $"Fast projection cannot source shadow property '{property.Name}' on projected type {clrType.Name}; " +
                    $"only the '{ObjectSnapshot.ShadowRefName}' shadow FK is supported.");
            columns.Add(new ColumnInfo(
                sqlHelper.DelimitIdentifier(columnName),
                property,
                // Reproduce EF's relational write semantics by using the converter from the property's
                // relational type mapping, which includes converters supplied by the type mapping and
                // not just those returned by IProperty.GetValueConverter() (e.g. HasConversion).
                isShadowSnapshotId ? null : property.GetRelationalTypeMapping().Converter,
                isShadowSnapshotId,
                pkPropertyNames.Contains(property.Name)));
        }

        var pkColumns = columns.Where(c => c.IsPrimaryKey).ToList();
        if (pkColumns.Count != 1)
            throw new NotSupportedException($"Fast projection requires a single-column primary key for {clrType.Name}");
        var pk = pkColumns[0];

        // Self-referencing FKs whose principal key is this table's primary key (e.g. Word.AntonymId
        // -> Word.Id). Their dependent value can be compared to another row's PK to order inserts.
        var primaryKey = entityType.FindPrimaryKey();
        var selfReferenceProperties = entityType.GetForeignKeys()
            .Where(fk => fk.PrincipalEntityType == entityType
                && fk.PrincipalKey == primaryKey
                && fk.Properties.Count == 1)
            .Select(fk => fk.Properties[0])
            .ToList();

        // Foreign keys to other projected rows, self references included. The SnapshotId shadow FK points at the
        // snapshot table, which a projected write never deletes from.
        var parentForeignKeys = entityType.GetForeignKeys()
            .Where(fk => fk.Properties.All(p => p.Name != ObjectSnapshot.ShadowRefName && !pkPropertyNames.Contains(p.Name)))
            .ToList();
        var foreignKeyColumns = columns
            .Where(c => parentForeignKeys.Any(fk => fk.Properties.Contains(c.Property)))
            .ToList();
        var parentTypes = parentForeignKeys.Select(fk => fk.PrincipalEntityType.ClrType).ToHashSet();

        var delimitedTable = sqlHelper.DelimitIdentifier(tableName, schema);
        var columnList = string.Join(",", columns.Select(c => c.DelimitedName));
        var parameterList = string.Join(",", columns.Select((_, i) => "@p" + i));
        var setClause = string.Join(",", columns.Where(c => !c.IsPrimaryKey)
            .Select(c => $"{c.DelimitedName}=excluded.{c.DelimitedName}"));
        var onConflict = string.IsNullOrEmpty(setClause)
            ? $"ON CONFLICT ({pk.DelimitedName}) DO NOTHING"
            : $"ON CONFLICT ({pk.DelimitedName}) DO UPDATE SET {setClause}";

        return new ProjectedTableInfo(
            columns,
            pk,
            selfReferenceProperties,
            foreignKeyColumns,
            parentTypes,
            // @p0 is the primary key, as in DeleteSql
            ReparentSql: foreignKeyColumns.Count == 0
                ? null
                : $"UPDATE {delimitedTable} SET {string.Join(",", foreignKeyColumns.Select((c, i) => $"{c.DelimitedName}=@p{i + 1}"))} WHERE {pk.DelimitedName}=@p0;",
            InsertSql: $"INSERT INTO {delimitedTable} ({columnList}) VALUES ({parameterList}) {onConflict};",
            DeleteSql: $"DELETE FROM {delimitedTable} WHERE {pk.DelimitedName}=@p0;");
    }

    /// <summary>
    /// Post-order DFS over FK edges so principal (parent) types come before dependents. Self
    /// references and FKs to non-projected types (e.g. the SnapshotId FK to Snapshots) are ignored.
    /// </summary>
    internal static List<Type> OrderTypesByDependency(IModel model, IEnumerable<Type> types)
    {
        var typeSet = types.ToHashSet();
        var ordered = new List<Type>(typeSet.Count);
        var visited = new HashSet<Type>();

        void Visit(Type type)
        {
            if (!visited.Add(type)) return;
            var entityType = model.FindEntityType(type);
            if (entityType is not null)
            {
                foreach (var fk in entityType.GetForeignKeys())
                {
                    var principal = fk.PrincipalEntityType.ClrType;
                    if (principal != type && typeSet.Contains(principal)) Visit(principal);
                }
            }
            ordered.Add(type);
        }

        foreach (var type in typeSet) Visit(type);
        return ordered;
    }

    internal sealed record ColumnInfo(
        string DelimitedName,
        IProperty Property,
        ValueConverter? Converter,
        bool IsShadowSnapshotId,
        bool IsPrimaryKey);

    internal sealed record ProjectedTableInfo(
        IReadOnlyList<ColumnInfo> Columns,
        ColumnInfo PrimaryKey,
        IReadOnlyList<IProperty> SelfReferenceProperties,
        IReadOnlyList<ColumnInfo> ForeignKeyColumns,
        IReadOnlySet<Type> ParentTypes,
        string? ReparentSql,
        string InsertSql,
        string DeleteSql);
}
