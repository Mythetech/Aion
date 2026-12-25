using Aion.Contracts.Database;

namespace Aion.Contracts.Queries.Editing;

public class EditableQueryResult : QueryResult
{
    public string? SourceTable { get; set; }
    public string? SourceSchema { get; set; }
    public string? SourceDatabase { get; set; }
    public Guid? ConnectionId { get; set; }
    public List<ColumnInfo> ColumnMetadata { get; set; } = [];

    public List<string> PrimaryKeyColumns => ColumnMetadata
        .Where(c => c.IsPrimaryKey)
        .Select(c => c.Name)
        .ToList();

    public bool HasPrimaryKey => PrimaryKeyColumns.Count > 0;

    /// <summary>
    /// Primary key columns that the result set does not include. Rows can only be targeted when this is empty.
    /// </summary>
    public List<string> MissingPrimaryKeyColumns => PrimaryKeyColumns
        .Where(pk => !Columns.Contains(pk, StringComparer.OrdinalIgnoreCase))
        .ToList();

    public bool IsEditable => HasPrimaryKey && !string.IsNullOrEmpty(SourceTable);

    public ColumnInfo? GetColumnInfo(string columnName)
    {
        return ColumnMetadata.FirstOrDefault(c =>
            c.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Puts applied values into the rows, so undoing one later counts as a new change.
    /// </summary>
    public void TakeOver(IEnumerable<PendingChange> applied)
    {
        foreach (var change in applied)
        {
            if (change.NewValues == null || change.RowIndex < 0 || change.RowIndex >= Rows.Count) continue;

            foreach (var column in change.GetModifiedColumns().ToList())
            {
                Rows[change.RowIndex][column] = change.NewValues[column]!;
            }
        }
    }

    public static EditableQueryResult FromQueryResult(
        QueryResult result,
        string? sourceTable = null,
        string? sourceSchema = null,
        string? sourceDatabase = null,
        Guid? connectionId = null,
        List<ColumnInfo>? columnMetadata = null)
    {
        return new EditableQueryResult
        {
            Columns = result.Columns,
            ColumnNames = result.ColumnNames,
            ColumnTypes = result.ColumnTypes,
            Rows = result.Rows,
            ExecutedAt = result.ExecutedAt,
            Error = result.Error,
            Cancelled = result.Cancelled,
            RowsAffected = result.RowsAffected,
            SourceTable = sourceTable,
            SourceSchema = sourceSchema,
            SourceDatabase = sourceDatabase,
            ConnectionId = connectionId,
            ColumnMetadata = columnMetadata ?? []
        };
    }
}
