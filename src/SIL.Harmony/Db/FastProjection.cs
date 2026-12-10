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
internal class FastProjection
{
    private readonly HarmonyConfig _crdtConfig;

    public FastProjection(IOptions<HarmonyConfig> crdtConfig)
    {
        _crdtConfig = crdtConfig.Value;
    }

    public async Task AddSnapshotsRawAsync(
        ICrdtDbContext dbContext,
        IReadOnlyCollection<ObjectSnapshot> snapshots,
        Func<IReadOnlyCollection<ObjectSnapshot>, ValueTask>? afterProjectedWrite = null)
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
                var latest = LatestPerEntity(snapshots);
                await ProjectAsync(dbContext, latest);
                if (latest.Count > 0 && afterProjectedWrite is not null)
                {
                    await afterProjectedWrite(latest.Values);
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
        Dictionary<Guid, ObjectSnapshot> latest)
    {
        EnsureSupportedProvider(dbContext.Database.ProviderName);
        var connection = dbContext.Database.GetDbConnection();
        var transaction = dbContext.Database.CurrentTransaction!.GetDbTransaction();
        var sqlHelper = dbContext.Database.GetService<ISqlGenerationHelper>();

        // 3. group by projected CLR type and order the types so FK parents are written first
        var byType = latest.Values
            .GroupBy(s => s.Entity.DbObject.GetType())
            .ToDictionary(g => g.Key, g => g.ToList());
        var orderedTypes = OrderTypesByDependency(dbContext.Model, byType.Keys);

        // deletes before upserts (like the slow path) so a unique value can be freed and re-inserted within the
        // same batch; children before parents (reverse dependency order) to satisfy FK constraints.
        var reparentedTypes = new HashSet<Type>();
        for (var i = orderedTypes.Count - 1; i >= 0; i--)
        {
            var deleted = byType[orderedTypes[i]].Where(s => s.EntityIsDeleted).ToList();
            if (deleted.Count == 0) continue;
            await ReparentRowsOfDeletedParentsAsync(dbContext, connection, transaction, sqlHelper, byType, orderedTypes[i], reparentedTypes);
            var info = GetTableInfo(dbContext, orderedTypes[i], sqlHelper);
            await DeletePerQueryAsync(connection, transaction, info, deleted);
        }

        // upserts: parents first
        foreach (var type in orderedTypes)
        {
            var live = byType[type].Where(s => !s.EntityIsDeleted).ToList();
            if (live.Count == 0) continue;
            var info = GetTableInfo(dbContext, type, sqlHelper);
            // within a single type's batch, order rows so a row referenced by another row's
            // self-FK (e.g. Word.AntonymId -> Word.Id) is inserted before the referencing row.
            live = OrderRowsBySelfReference(info, live);
            await UpsertPerQueryAsync(connection, transaction, info, live);
        }
    }

    /// <summary>
    /// The deletes run before the upserts, so a row that moves away from a parent this batch deletes would still
    /// point at that parent when its row goes. With ON DELETE CASCADE the database then deletes the row and every row
    /// below it, and the upserts only bring back the rows that are in this batch. So before the rows of
    /// <paramref name="parentType"/> go, the live rows of each type with a foreign key to it get their foreign keys
    /// written, which is the only part of them the deletes care about, along with every column of a unique index that
    /// holds one of them, and of a unique index that holds one of those, and so on. Their own type's deletes ran first (children before parents), so such an index
    /// can take a value one of those deletes freed. The rest of the row waits for the upserts, because a unique value
    /// may only be free once every delete is done.
    /// </summary>
    /// <param name="reparentedTypes">the types written this way earlier in the batch; their foreign keys are final</param>
    private async Task ReparentRowsOfDeletedParentsAsync(
        ICrdtDbContext dbContext,
        DbConnection connection,
        DbTransaction transaction,
        ISqlGenerationHelper sqlHelper,
        Dictionary<Type, List<ObjectSnapshot>> byType,
        Type parentType,
        HashSet<Type> reparentedTypes)
    {
        foreach (var (type, snapshots) in byType)
        {
            if (reparentedTypes.Contains(type)) continue;
            var info = GetTableInfo(dbContext, type, sqlHelper);
            if (info.ReparentSql is null || !info.ParentTypes.Contains(parentType)) continue;
            var live = snapshots.Where(s => !s.EntityIsDeleted).ToList();
            if (live.Count == 0) continue;
            // a new parent may not have its row until the upserts
            if (reparentedTypes.Count == 0) await DeferForeignKeysAsync(connection, transaction);
            reparentedTypes.Add(type);

            await ExecutePerRowAsync(connection, transaction, info.ReparentSql, [info.PrimaryKey, .. info.ReparentColumns], live);
        }
    }

    /// <summary>
    /// Moves the check of every foreign key to the commit, while ON DELETE actions still run with their statement.
    /// SQLite checks the deferred violations at COMMIT and then turns this off by itself. Never turn it off by hand
    /// before then: that discards every violation counted while it was on, so a row left without its parent would
    /// commit silently.
    /// </summary>
    private static async Task DeferForeignKeysAsync(DbConnection connection, DbTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA defer_foreign_keys = ON;";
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

        // Foreign keys to other projected rows, self references included, that a parent's delete would act on.
        // ON DELETE SET NULL leaves the row and the rows below it in place, and the upsert writes its final value.
        // The SnapshotId shadow FK points at the snapshot table, which a projected write never deletes from.
        var parentForeignKeys = entityType.GetForeignKeys()
            .Where(fk => fk.DeleteBehavior != DeleteBehavior.SetNull
                && fk.Properties.All(p => p.Name != ObjectSnapshot.ShadowRefName && !pkPropertyNames.Contains(p.Name)))
            .ToList();
        // A unique index is checked against the whole row, so a re-parent that wrote only the foreign keys could pair
        // them with a value the upsert is about to change and collide. So it also writes every column of a unique
        // index that holds a column it writes, until no index adds one.
        var reparentProperties = parentForeignKeys.SelectMany(fk => fk.Properties).ToHashSet();
        var uniqueIndexes = entityType.GetIndexes().Where(index => index.IsUnique).ToList();
        bool added;
        do
        {
            added = false;
            foreach (var index in uniqueIndexes.Where(index => index.Properties.Any(reparentProperties.Contains)))
                foreach (var property in index.Properties)
                    added |= reparentProperties.Add(property);
        } while (added);
        var reparentColumns = columns
            .Where(c => !c.IsPrimaryKey && reparentProperties.Contains(c.Property))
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
            reparentColumns,
            parentTypes,
            // @p0 is the primary key, as in DeleteSql
            ReparentSql: reparentColumns.Count == 0
                ? null
                : $"UPDATE {delimitedTable} SET {string.Join(",", reparentColumns.Select((c, i) => $"{c.DelimitedName}=@p{i + 1}"))} WHERE {pk.DelimitedName}=@p0;",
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
        IReadOnlyList<ColumnInfo> ReparentColumns,
        IReadOnlySet<Type> ParentTypes,
        string? ReparentSql,
        string InsertSql,
        string DeleteSql);
}
