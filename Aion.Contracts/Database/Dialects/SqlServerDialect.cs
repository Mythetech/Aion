namespace Aion.Contracts.Database.Dialects;

/// <summary>
/// SQL Server literal and identifier rules.
/// </summary>
public sealed class SqlServerDialect : SqlDialect
{
    public static SqlServerDialect Instance { get; } = new();

    public override string QuoteIdentifier(string identifier) =>
        $"[{identifier.Replace("]", "]]")}]";

    protected override string FormatString(string value) => $"N'{value.Replace("'", "''")}'";

    protected override string FormatBoolean(bool value) => value ? "1" : "0";

    protected override string FormatBytes(byte[] value) => $"0x{Convert.ToHexString(value)}";

    public override string CreateTableTemplate() =>
        """
        CREATE TABLE [dbo].[new_table] (
            [id] int IDENTITY(1,1) NOT NULL PRIMARY KEY,
            [name] nvarchar(100) NOT NULL,
            [created_at] datetime2 NOT NULL DEFAULT SYSUTCDATETIME()
        );
        """;

    public override string FindTable(string name) =>
        $"""
        SELECT s.name AS schema_name, o.name AS table_name
        FROM sys.objects o
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        WHERE o.object_id = OBJECT_ID({FormatString(name)});
        """;

    public override string SetSavepoint(string name) => $"SAVE TRANSACTION {QuoteIdentifier(name)}";

    public override string RollBackToSavepoint(string name) => $"ROLLBACK TRANSACTION {QuoteIdentifier(name)}";

    public override string? ReleaseSavepoint(string name) => null;

    public override string SelectRows(string qualifiedTable, string? predicate = null, int? limit = null) =>
        $"SELECT {(limit is { } count ? $"TOP ({count.ToString(System.Globalization.CultureInfo.InvariantCulture)}) " : "")}* FROM {qualifiedTable}{WhereClause(predicate)};";
}
