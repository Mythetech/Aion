using Aion.Contracts.Database;

namespace Aion.Web.Providers;

/// <summary>
/// One row of SQLite's PRAGMA foreign_key_list. <see cref="Position"/> is the column's 0-based place in its key.
/// <see cref="ToColumn"/> is null when the declaration names only the table, as in REFERENCES customers.
/// </summary>
public sealed record SqliteForeignKeyRow(int Position, string ReferencedTable, string FromColumn, string? ToColumn);

public static class SqliteForeignKeys
{
    /// <summary>
    /// The foreign keys of a table. <paramref name="referencedTables"/> holds the columns of the tables that are
    /// referenced without a column, by the name used in <paramref name="rows"/>.
    /// </summary>
    public static List<ForeignKeyInfo> Resolve(
        string table,
        IReadOnlyList<SqliteForeignKeyRow> rows,
        IReadOnlyDictionary<string, IReadOnlyList<SqliteTableInfoRow>> referencedTables)
    {
        var foreignKeys = new List<ForeignKeyInfo>();

        foreach (var row in rows)
        {
            // Without a primary key to stand in for the missing column, there is nothing to look up.
            if ((row.ToColumn ?? PrimaryKeyColumn(row, referencedTables)) is not { } referencedColumn) continue;

            foreignKeys.Add(new ForeignKeyInfo
            {
                ConstraintName = $"fk_{table}_{row.FromColumn}",
                ColumnName = row.FromColumn,
                ReferencedTable = row.ReferencedTable,
                ReferencedColumn = referencedColumn
            });
        }

        return foreignKeys;
    }

    private static string? PrimaryKeyColumn(
        SqliteForeignKeyRow row, IReadOnlyDictionary<string, IReadOnlyList<SqliteTableInfoRow>> referencedTables) =>
        referencedTables.GetValueOrDefault(row.ReferencedTable)?
            .FirstOrDefault(column => column.PrimaryKeyPosition == row.Position + 1)?.Name;
}
