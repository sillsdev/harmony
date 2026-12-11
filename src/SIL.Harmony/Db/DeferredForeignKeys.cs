using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace SIL.Harmony.Db;

/// <summary>
/// Projection defers foreign key checks to the commit (<see cref="FastProjection.DeferForeignKeyChecks"/>), where
/// SQLite reports a violation without naming a table or row. A failed commit leaves the transaction open, so the
/// violating rows can still be listed before the rollback.
/// </summary>
internal static class DeferredForeignKeys
{
    private const int SqliteConstraintForeignKey = 787;
    private const int MaxListed = 10;

    public static async Task CommitAsync(ICrdtDbContext dbContext, IDbContextTransaction transaction)
    {
        try
        {
            await transaction.CommitAsync();
        }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == SqliteConstraintForeignKey)
        {
            var violations = await ListViolations(dbContext, transaction.GetDbTransaction());
            if (violations.Count == 0) throw;
            throw new InvalidOperationException(
                "Rolled back because projected rows would point at rows that don't exist:" + Environment.NewLine +
                string.Join(Environment.NewLine, violations) + Environment.NewLine +
                "Either a change set a reference to an entity that doesn't exist, or the entity's GetReferences or " +
                "RemoveReference doesn't cover this foreign key, so deleting the parent left the reference in place.",
                e);
        }
    }

    private static async Task<List<string>> ListViolations(ICrdtDbContext dbContext, DbTransaction transaction)
    {
        var sqlHelper = dbContext.Database.GetService<ISqlGenerationHelper>();
        var violations = new List<(string Table, long RowId, string Parent, string Column)>();
        await using (var command = transaction.Connection!.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT c."table", c.rowid, c.parent, l."from"
                FROM pragma_foreign_key_check() c
                JOIN pragma_foreign_key_list(c."table") l ON l.id = c.fkid
                LIMIT {MaxListed}
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                violations.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
        }

        var described = new List<string>(violations.Count);
        foreach (var (table, rowId, parent, column) in violations)
        {
            var entityType = dbContext.Model.GetEntityTypes().FirstOrDefault(e => e.GetTableName() == table);
            var keyColumn = entityType?.FindPrimaryKey()?.Properties.Single().GetColumnName() ?? "rowid";
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"SELECT {sqlHelper.DelimitIdentifier(keyColumn)}, {sqlHelper.DelimitIdentifier(column)} FROM {sqlHelper.DelimitIdentifier(table)} WHERE rowid = {rowId}";
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) continue;
            described.Add($"  {table} {reader.GetValue(0)} has {column} {reader.GetValue(1)}, which isn't in {parent}");
        }
        return described;
    }
}
