using System.Globalization;
using System.Text;
using Aion.Contracts.Database;
using Aion.Contracts.Database.Dialects;
using Aion.Contracts.Queries;
using SqliteWasmBlazor;

namespace Aion.Web.Providers;

public class SqliteWasmProvider : IDatabaseProvider, IDatabaseIndexProvider, IQueryPlanParsingProvider, IDatabaseRowEditingProvider,
    IEstimatedQueryPlanProvider, IManagedDatabaseProvider, ISqlDialectProvider, IDatabaseViewProvider
{
    private const string StillRunningMessage =
        "Stopped waiting for the statement. SQLite in the browser can't interrupt one, so its changes may still be made. Check the data before running it again.";

    private const string TransactionNotOpenMessage = "This transaction is no longer open. Roll back to clear it.";

    private readonly ISqliteWasmDatabaseService _databaseService;
    private readonly Dictionary<string, (SqliteWasmConnection Connection, SqliteWasmTransaction Transaction)> _activeTransactions = new();

    // The SQLite worker shares one handle per database across every connection, so an open BEGIN
    // would silently absorb statements from other tabs. Only one transaction per database is allowed
    // and everything else is refused until it ends. Keyed by database name, valued by transaction id.
    private readonly Dictionary<string, string> _transactionByDatabase = new();

    public SqliteWasmProvider(ISqliteWasmDatabaseService databaseService)
    {
        _databaseService = databaseService;
    }

    public IStandardDatabaseCommands Commands { get; } = new SqliteWasmCommands();
    public SqlDialect Dialect => SqliteDialect.Instance;
    public DatabaseType DatabaseType => DatabaseType.WasmSQLite;
    public IReadOnlyList<string> SystemSchemas { get; } = [];

    // Each in-browser connection is bound to the one database named in its connection string. Listing every
    // known SQLite database here made one connection show, and Clear Database wipe, all of them.
    public Task<List<string>?> GetDatabasesAsync(string connectionString)
    {
        var name = ExtractDatabaseName(connectionString);
        return Task.FromResult<List<string>?>(name is null ? [] : [name]);
    }

    // SQLite creates the database file the first time a connection opens it.
    public Task EnsureDatabaseAsync(string name) => Task.CompletedTask;

    public async Task<List<TableInfo>> GetTablesAsync(string connectionString, string database)
    {
        var names = new List<string>();
        var countable = new List<string>();

        using var conn = new SqliteWasmConnection(BuildConnectionString(database));
        await conn.OpenAsync();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name, sql LIKE 'CREATE VIRTUAL TABLE%' FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                names.Add(name);

                // Counting a virtual table runs its module, which may be slow or missing from this build.
                if (reader.IsDBNull(1) || reader.GetInt64(1) == 0)
                    countable.Add(name);
            }
        }

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var statement in SqliteCatalogSql.CountRows(countable))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = statement;

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                counts[countable[(int)reader.GetInt64(0)]] = reader.GetInt64(1);
            }
        }

        return names
            .Select(name => new TableInfo("", name)
            {
                RowCount = counts.TryGetValue(name, out var rows) ? TableRowCount.Exact(rows) : null
            })
            .ToList();
    }

    public async Task<List<TableInfo>> GetViewsAsync(string connectionString, string database)
    {
        var views = new List<TableInfo>();

        using var conn = new SqliteWasmConnection(BuildConnectionString(database));
        await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='view' ORDER BY name";

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            views.Add(new TableInfo("", reader.GetString(0)));
        }

        return views;
    }

    public async Task<List<ColumnInfo>> GetColumnsAsync(string connectionString, string database, string schema, string table)
    {
        using var conn = new SqliteWasmConnection(BuildConnectionString(database));
        await conn.OpenAsync();

        var columns = SqliteTableInfo.ToColumns(await ReadTableInfoAsync(conn, table));

        var foreignKeys = await GetForeignKeysAsync(connectionString, database, schema, table);
        foreach (var fk in foreignKeys)
        {
            var column = columns.FirstOrDefault(c => c.Name == fk.ColumnName);
            if (column != null)
                column.ForeignKey = fk;
        }

        return columns;
    }

    public async Task<List<ForeignKeyInfo>> GetForeignKeysAsync(string connectionString, string database, string schema, string table)
    {
        using var conn = new SqliteWasmConnection(BuildConnectionString(database));
        await conn.OpenAsync();

        var rows = new List<SqliteForeignKeyRow>();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = SqliteCatalogSql.ForeignKeyList(table);

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(new SqliteForeignKeyRow(
                    Position: reader.GetInt32(1),
                    ReferencedTable: reader.GetString(2),
                    FromColumn: reader.GetString(3),
                    ToColumn: reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        var referencedTables = new Dictionary<string, IReadOnlyList<SqliteTableInfoRow>>();
        foreach (var referenced in rows.Where(row => row.ToColumn is null).Select(row => row.ReferencedTable).Distinct())
        {
            referencedTables[referenced] = await ReadTableInfoAsync(conn, referenced);
        }

        return SqliteForeignKeys.Resolve(table, rows, referencedTables);
    }

    private static async Task<List<SqliteTableInfoRow>> ReadTableInfoAsync(SqliteWasmConnection conn, string table)
    {
        var rows = new List<SqliteTableInfoRow>();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = SqliteCatalogSql.TableInfo(table);

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new SqliteTableInfoRow(
                Name: reader.GetString(1),
                DeclaredType: reader.GetString(2),
                NotNull: reader.GetInt32(3) != 0,
                DefaultValue: reader.IsDBNull(4) ? null : reader.GetString(4),
                PrimaryKeyPosition: reader.GetInt32(5),
                Hidden: reader.GetInt32(6)));
        }

        return rows;
    }

    public async Task<QueryResult> ExecuteQueryAsync(string connectionString, string query, CancellationToken cancellationToken)
    {
        var result = new QueryResult();

        try
        {
            var dbName = ExtractDatabaseName(connectionString);
            if (string.IsNullOrEmpty(dbName))
            {
                result.Error = "No database specified";
                return result;
            }

            using var conn = new SqliteWasmConnection(BuildConnectionString(dbName));
            await conn.OpenAsync(cancellationToken);

            if (_transactionByDatabase.ContainsKey(dbName))
            {
                result.Error = OpenTransactionMessage(dbName);
                return result;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = query;

            if (IsNonQuery(query))
            {
                var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
                result.RowsAffected = IsDataModification(query) ? await CountChangesAsync(conn, null, affected, cancellationToken) : null;
                return result;
            }

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

            await QueryResultReader.ReadAsync(reader, result, cancellationToken);
            SqliteWasmNumbers.Restore(result);

            return result;
        }
        catch (OperationCanceledException) when (SqliteStatements.MayChangeData(query))
        {
            return new QueryResult { Error = StillRunningMessage, Cancelled = true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Error = ex.Message;
            return result;
        }
    }

    public string UpdateConnectionString(string connectionString, string database)
        => BuildConnectionString(database);

    public int GetDefaultPort() => 0;

    public bool ValidateConnectionString(string connectionString, out string? error)
    {
        error = null;
        return true;
    }

    public async Task<QueryPlan> GetEstimatedPlanAsync(string connectionString, string query)
    {
        try
        {
            return await GetEstimatedPlanAsync(connectionString, query, CancellationToken.None);
        }
        catch (Exception ex)
        {
            return new QueryPlan { PlanType = "Estimated", PlanFormat = "TEXT", PlanContent = $"Error getting plan: {ex.Message}" };
        }
    }

    public async Task<QueryPlan> GetEstimatedPlanAsync(string connectionString, string query, CancellationToken cancellationToken)
    {
        var refusal = QueryPlanStatementGuard.RequireSingleStatement(query);
        if (refusal != null) throw new InvalidOperationException(refusal);

        var dbName = ExtractDatabaseName(connectionString);

        using var conn = new SqliteWasmConnection(BuildConnectionString(dbName!));
        await conn.OpenAsync(cancellationToken);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"EXPLAIN QUERY PLAN {QueryPlanStatementGuard.TrimTrailingTerminators(query)}";

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var sb = new StringBuilder();
        while (await reader.ReadAsync(cancellationToken))
        {
            sb.AppendLine(reader.GetString(3));
        }

        return new QueryPlan { PlanType = "Estimated", PlanFormat = "TEXT", PlanContent = sb.ToString() };
    }

    public async Task<QueryPlan> GetActualPlanAsync(string connectionString, string query)
    {
        return await GetEstimatedPlanAsync(connectionString, query);
    }

    public async Task<TransactionInfo> BeginTransactionAsync(string connectionString)
    {
        var dbName = ExtractDatabaseName(connectionString)!;
        if (_transactionByDatabase.ContainsKey(dbName))
        {
            throw new InvalidOperationException(OpenTransactionMessage(dbName));
        }

        var transaction = new TransactionInfo();
        _transactionByDatabase[dbName] = transaction.Id;

        var conn = new SqliteWasmConnection(BuildConnectionString(dbName));
        try
        {
            await conn.OpenAsync();
            var dbTransaction = (SqliteWasmTransaction)await conn.BeginTransactionAsync();
            _activeTransactions[transaction.Id] = (conn, dbTransaction);
            return transaction;
        }
        catch
        {
            _transactionByDatabase.Remove(dbName);
            conn.Dispose();
            throw;
        }
    }

    public async Task CommitTransactionAsync(string connectionString, string transactionId)
    {
        if (!_activeTransactions.TryGetValue(transactionId, out var entry))
        {
            throw new InvalidOperationException(TransactionNotOpenMessage);
        }

        // Tracking is only released once COMMIT succeeds, so after a failure Rollback can still end
        // the shared session's transaction instead of leaving it open for other tabs to fall into.
        await entry.Transaction.CommitAsync();
        ReleaseTransaction(transactionId, entry);
    }

    public async Task RollbackTransactionAsync(string connectionString, string transactionId)
    {
        if (!_activeTransactions.TryGetValue(transactionId, out var entry)) return;

        try
        {
            await entry.Transaction.RollbackAsync();
        }
        finally
        {
            ReleaseTransaction(transactionId, entry);
        }
    }

    private void ReleaseTransaction(string transactionId, (SqliteWasmConnection Connection, SqliteWasmTransaction Transaction) entry)
    {
        _activeTransactions.Remove(transactionId);
        foreach (var database in _transactionByDatabase.Where(pair => pair.Value == transactionId).Select(pair => pair.Key).ToList())
        {
            _transactionByDatabase.Remove(database);
        }

        entry.Transaction.Dispose();
        entry.Connection.Dispose();
    }

    public async Task<QueryResult> ExecuteInTransactionAsync(string connectionString, string query, string transactionId, CancellationToken cancellationToken)
    {
        if (!_activeTransactions.TryGetValue(transactionId, out var entry))
            return new QueryResult { Error = TransactionNotOpenMessage };

        if (TransactionStatementGuard.ForSqlite(query) is { } refusal)
            return new QueryResult { Error = refusal };

        var result = new QueryResult();
        try
        {
            using var cmd = entry.Connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Transaction = entry.Transaction;

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

            await QueryResultReader.ReadAsync(reader, result, cancellationToken);
            SqliteWasmNumbers.Restore(result);

            if (IsDataModification(query))
            {
                result.RowsAffected = await CountChangesAsync(entry.Connection, entry.Transaction, reader.RecordsAffected, cancellationToken);
            }

            return result;
        }
        catch (OperationCanceledException) when (SqliteStatements.MayChangeData(query))
        {
            return new QueryResult { Error = StillRunningMessage, Cancelled = true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Error = ex.Message;
            if (await HasEndedAsync(entry.Connection))
            {
                await RollbackTransactionAsync(connectionString, transactionId);
                result.Error += " SQLite rolled back the whole transaction, so none of its changes were kept.";
                result.TransactionEnded = true;
            }

            return result;
        }
    }

    /// <summary>
    /// SQLite ends the transaction itself on errors such as a full disk or a conflict handled with ROLLBACK. It has no
    /// SQL to ask whether one is open, but BEGIN only succeeds when none is, and rolling back then ends that one.
    /// </summary>
    private static async Task<bool> HasEndedAsync(SqliteWasmConnection connection)
    {
        try
        {
            using var probe = connection.CreateCommand();
            probe.CommandText = "BEGIN";
            await probe.ExecuteNonQueryAsync();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<List<IndexInfo>> GetIndexesAsync(string connectionString, string database)
    {
        var indexes = new List<IndexInfo>();

        using var conn = new SqliteWasmConnection(BuildConnectionString(database));
        await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT il.name, il.""unique"", il.origin = 'pk', ii.name as col_name, m.name as table_name
            FROM sqlite_master m
            JOIN pragma_index_list(m.name) il
            JOIN pragma_index_info(il.name) ii
            WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite_%'
            ORDER BY m.name, il.name, ii.seqno";

        var indexMap = new Dictionary<string, (string Table, bool IsUnique, bool IsPrimary, List<string> Columns)>();

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var indexName = reader.GetString(0);
            var isUnique = reader.GetInt64(1) == 1;
            var isPrimary = reader.GetInt64(2) == 1;
            var colName = reader.GetString(3);
            var tableName = reader.GetString(4);

            if (!indexMap.TryGetValue(indexName, out var mapEntry))
            {
                mapEntry = (tableName, isUnique, isPrimary, new List<string>());
                indexMap[indexName] = mapEntry;
            }
            mapEntry.Columns.Add(colName);
        }

        foreach (var (name, (table, isUnique, isPrimary, columns)) in indexMap)
        {
            indexes.Add(new IndexInfo(
                Schema: "",
                TableSchema: "",
                TableName: table,
                Name: name,
                IsUnique: isUnique,
                IsPrimary: isPrimary,
                Columns: columns));
        }

        return indexes;
    }

    public async Task<byte[]> ExportDatabaseAsync(string name)
    {
        return await _databaseService.ExportDatabaseAsync($"{name}.db");
    }

    public async Task ImportDatabaseAsync(string name, byte[] data)
    {
        await _databaseService.ImportDatabaseAsync($"{name}.db", data);
    }

    public Task<bool> DatabaseExistsAsync(string name) => _databaseService.ExistsDatabaseAsync($"{name}.db");

    public async Task DeleteDatabaseAsync(string name)
    {
        await _databaseService.DeleteDatabaseAsync($"{name}.db");
    }

    private static string OpenTransactionMessage(string dbName) =>
        $"Database '{dbName}' has an open transaction in a query tab. SQLite runs every tab on one session here, " +
        "so commit or roll back that transaction first.";

    private static bool IsNonQuery(string query)
    {
        var trimmed = query.TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DROP", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ALTER", StringComparison.OrdinalIgnoreCase);
    }

    // The sqlite worker only reads sqlite3_changes() for these statements; for anything else the value is stale.
    private static bool IsDataModification(string query)
    {
        var trimmed = query.TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    // The library reports 0 for a count from 256 up, so SQLite itself is asked before saying nothing changed.
    private static async Task<int> CountChangesAsync(
        SqliteWasmConnection connection, SqliteWasmTransaction? transaction, int reported, CancellationToken cancellationToken)
    {
        if (reported != 0) return reported;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT changes()";
        cmd.Transaction = transaction;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static string BuildConnectionString(string database)
        => $"Data Source={database}.db";

    private static string? ExtractDatabaseName(string connectionString)
    {
        const string prefix = "Data Source=";
        const string suffix = ".db";

        var idx = connectionString.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        var start = idx + prefix.Length;
        var rest = connectionString[start..];

        var semicolonIdx = rest.IndexOf(';');
        var dataSource = semicolonIdx >= 0 ? rest[..semicolonIdx] : rest;

        if (dataSource.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            dataSource = dataSource[..^suffix.Length];

        return string.IsNullOrWhiteSpace(dataSource) ? null : dataSource;
    }
}
