using System.Collections.Concurrent;
using Aion.Contracts.Database;
using Aion.Contracts.Queries;
using LiteDB;

namespace Aion.Core.Database.LiteDB;

public class LiteDBProvider : IDatabaseProvider, IDatabaseIndexProvider, IQueryPlanParsingProvider
{
    private const string TransactionNotOpenMessage = "This transaction is no longer open. Roll back to clear it.";

    private readonly ConcurrentDictionary<string, LiteDBTransaction> _activeTransactions = new();

    public IStandardDatabaseCommands Commands { get; } = new LiteDBCommands();
    public DatabaseType DatabaseType => DatabaseType.LiteDB;
    public IReadOnlyList<string> SystemSchemas { get; } = [];

    public Task<List<string>?> GetDatabasesAsync(string connectionString)
    {
        var cs = new ConnectionString(connectionString);
        var filename = Path.GetFileNameWithoutExtension(cs.Filename) ?? "Database";
        return Task.FromResult<List<string>?>(new List<string> { filename });
    }

    public Task<List<TableInfo>> GetTablesAsync(string connectionString, string database)
    {
        var collections = new List<TableInfo>();

        try
        {
            using var db = new LiteDatabase(connectionString);

            // The file is local, so an exact count costs one pass over the _id index rather than a round trip.
            foreach (var name in db.GetCollectionNames())
            {
                if (!name.StartsWith('$'))
                {
                    collections.Add(new TableInfo("", name) { RowCount = TableRowCount.Exact(db.GetCollection(name).LongCount()) });
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"LiteDB GetTablesAsync error: {ex.Message}");
            throw;
        }

        return Task.FromResult(collections.OrderBy(c => c.Name).ToList());
    }

    public Task<List<ColumnInfo>> GetColumnsAsync(string connectionString, string database, string schema, string collection)
    {
        var columns = new Dictionary<string, ColumnInfo>();

        using var db = new LiteDatabase(connectionString);
        var col = db.GetCollection(collection);

        const int sampleSize = 100;
        var documents = col.FindAll().Take(sampleSize).ToList();

        columns["_id"] = new ColumnInfo
        {
            Name = "_id",
            DataType = "ObjectId",
            IsNullable = false,
            IsPrimaryKey = true,
            IsIdentity = true
        };

        foreach (var doc in documents)
        {
            InferSchemaFromDocument(doc, columns, "");
        }

        return Task.FromResult(columns.Values
            .OrderBy(c => c.Name == "_id" ? "" : c.Name)
            .ToList());
    }

    public Task<List<ForeignKeyInfo>> GetForeignKeysAsync(string connectionString, string database, string schema, string table)
    {
        // LiteDB is a document database without foreign key constraints
        return Task.FromResult(new List<ForeignKeyInfo>());
    }

    public Task<List<IndexInfo>> GetIndexesAsync(string connectionString, string database)
    {
        var indexes = new List<IndexInfo>();

        try
        {
            using var db = new LiteDatabase(connectionString);

            // LiteDB exposes all indexes via the $indexes virtual system collection.
            // Each row has: collection, name, expression, unique, type
            var reader = db.Execute("SELECT * FROM $indexes");

            foreach (var value in reader.ToEnumerable())
            {
                if (!value.IsDocument) continue;
                var doc = value.AsDocument;

                var collection = doc.ContainsKey("collection") ? doc["collection"].AsString : "";
                if (collection.StartsWith('$')) continue; // skip internal system collections

                var name = doc.ContainsKey("name") ? doc["name"].AsString : "";
                var expression = doc.ContainsKey("expression") ? doc["expression"].AsString : "";
                var unique = doc.ContainsKey("unique") && doc["unique"].AsBoolean;
                // LiteDB's _id index is always unique and is effectively the primary key
                var isPrimary = string.Equals(name, "_id", StringComparison.OrdinalIgnoreCase);

                indexes.Add(new IndexInfo(
                    Schema: "",
                    TableSchema: "",
                    TableName: collection,
                    Name: name,
                    IsUnique: unique || isPrimary,
                    IsPrimary: isPrimary,
                    Columns: string.IsNullOrEmpty(expression) ? Array.Empty<string>() : new[] { expression }));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"LiteDB GetIndexesAsync error: {ex.Message}");
            throw;
        }

        return Task.FromResult(indexes
            .OrderBy(i => i.TableName)
            .ThenBy(i => i.Name)
            .ToList());
    }

    private void InferSchemaFromDocument(BsonDocument doc, Dictionary<string, ColumnInfo> columns, string prefix)
    {
        foreach (var element in doc)
        {
            var fieldName = string.IsNullOrEmpty(prefix) ? element.Key : $"{prefix}.{element.Key}";

            if (fieldName == "_id") continue; // Already handled

            var bsonType = GetBsonTypeName(element.Value);

            if (!columns.ContainsKey(fieldName))
            {
                columns[fieldName] = new ColumnInfo
                {
                    Name = fieldName,
                    DataType = bsonType,
                    IsNullable = true, // All fields nullable in schemaless DB
                    IsPrimaryKey = false,
                    IsIdentity = false
                };
            }
            else
            {
                if (columns[fieldName].DataType != bsonType &&
                    columns[fieldName].DataType != "Mixed" &&
                    bsonType != "Null")
                {
                    columns[fieldName] = new ColumnInfo
                    {
                        Name = fieldName,
                        DataType = "Mixed",
                        IsNullable = true,
                        IsPrimaryKey = false,
                        IsIdentity = false
                    };
                }
            }

            if (element.Value.IsDocument)
            {
                InferSchemaFromDocument(element.Value.AsDocument, columns, fieldName);
            }
        }
    }

    private static string GetBsonTypeName(BsonValue value)
    {
        return value.Type switch
        {
            BsonType.Null => "Null",
            BsonType.Int32 => "Int32",
            BsonType.Int64 => "Int64",
            BsonType.Double => "Double",
            BsonType.Decimal => "Decimal",
            BsonType.String => "String",
            BsonType.Document => "Document",
            BsonType.Array => "Array",
            BsonType.Binary => "Binary",
            BsonType.ObjectId => "ObjectId",
            BsonType.Guid => "Guid",
            BsonType.Boolean => "Boolean",
            BsonType.DateTime => "DateTime",
            BsonType.MinValue => "MinValue",
            BsonType.MaxValue => "MaxValue",
            _ => "Unknown"
        };
    }

    public Task<QueryResult> ExecuteQueryAsync(string connectionString, string query, CancellationToken cancellationToken)
    {
        var result = new QueryResult();

        try
        {
            using var db = new LiteDatabase(connectionString);

            var reader = db.Execute(query);

            if (reader.HasValues)
            {
                var isFirstRow = true;

                foreach (var value in reader.ToEnumerable())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (value.IsDocument)
                    {
                        var doc = value.AsDocument;

                        // Build columns from first document
                        if (isFirstRow)
                        {
                            foreach (var key in doc.Keys)
                            {
                                result.Columns.Add(key);
                            }
                            isFirstRow = false;
                        }

                        var row = new Dictionary<string, object>();
                        foreach (var col in result.Columns)
                        {
                            if (doc.ContainsKey(col))
                            {
                                row[col] = ConvertBsonValue(doc[col])!;
                            }
                            else
                            {
                                row[col] = null!;
                            }
                        }

                        foreach (var key in doc.Keys)
                        {
                            if (!result.Columns.Contains(key))
                            {
                                result.Columns.Add(key);
                                row[key] = ConvertBsonValue(doc[key])!;
                            }
                        }

                        result.Rows.Add(row);
                    }
                    else
                    {
                        if (isFirstRow)
                        {
                            result.Columns.Add("Result");
                            isFirstRow = false;
                        }
                        result.Rows.Add(new Dictionary<string, object>
                        {
                            ["Result"] = ConvertBsonValue(value)!
                        });
                    }
                }
            }

            SetRowsAffected(query, result);
            return Task.FromResult(result);
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            return Task.FromResult(result);
        }
        catch (Exception ex)
        {
            result.SetError(LiteDBErrors.ToQueryError(ex, query));
            return Task.FromResult(result);
        }
    }

    // LiteDB answers INSERT, UPDATE and DELETE with a single number: the count of documents it touched.
    private static void SetRowsAffected(string query, QueryResult result)
    {
        var command = query.TrimStart();
        var isWrite = command.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || command.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || command.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);

        if (isWrite && result.Rows.Count == 1 && result.Rows[0].GetValueOrDefault("Result") is int count)
        {
            result.RowsAffected = count;
        }
    }

    private static object? ConvertBsonValue(BsonValue value)
    {
        if (value.IsNull) return null;
        if (value.IsInt32) return value.AsInt32;
        if (value.IsInt64) return value.AsInt64;
        if (value.IsDouble) return value.AsDouble;
        if (value.IsDecimal) return value.AsDecimal;
        if (value.IsString) return value.AsString;
        if (value.IsBoolean) return value.AsBoolean;
        if (value.IsDateTime) return value.AsDateTime;
        if (value.IsGuid) return value.AsGuid;
        if (value.IsObjectId) return value.AsObjectId.ToString();
        if (value.IsDocument) return JsonSerializer.Serialize(value.AsDocument);
        if (value.IsArray) return JsonSerializer.Serialize(value.AsArray);
        if (value.IsBinary) return Convert.ToBase64String(value.AsBinary);

        return value.ToString();
    }

    public string UpdateConnectionString(string connectionString, string database)
    {
        return connectionString;
    }

    public int GetDefaultPort() => -1; // File-based, no port

    public bool ValidateConnectionString(string connectionString, out string? error)
    {
        try
        {
            var cs = new ConnectionString(connectionString);

            if (string.IsNullOrEmpty(cs.Filename))
            {
                error = "Filename is required";
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public Task<QueryPlan> GetEstimatedPlanAsync(string connectionString, string query)
    {
        return Task.FromResult(new QueryPlan
        {
            PlanType = "Estimated",
            PlanFormat = "TEXT",
            PlanContent = "Query plans are not supported for LiteDB.\n\nLiteDB uses internal indexing for query optimization.\nUse EXPLAIN pragma commands to view index usage:\n\nSELECT $ FROM $indexes"
        });
    }

    public Task<QueryPlan> GetActualPlanAsync(string connectionString, string query)
    {
        return Task.FromResult(new QueryPlan
        {
            PlanType = "Actual",
            PlanFormat = "TEXT",
            PlanContent = "Query plans are not supported for LiteDB.\n\nLiteDB uses internal indexing for query optimization.\nUse EXPLAIN pragma commands to view index usage:\n\nSELECT $ FROM $indexes"
        });
    }

    public async Task<TransactionInfo> BeginTransactionAsync(string connectionString)
    {
        var transactionInfo = new TransactionInfo();
        _activeTransactions[transactionInfo.Id] = await LiteDBTransaction.BeginAsync(connectionString);
        return transactionInfo;
    }

    public async Task CommitTransactionAsync(string connectionString, string transactionId)
    {
        if (!_activeTransactions.TryRemove(transactionId, out var transaction))
        {
            throw new InvalidOperationException(TransactionNotOpenMessage);
        }

        await transaction.EndAsync(db =>
        {
            if (!db.Commit()) throw new InvalidOperationException(TransactionNotOpenMessage);
        });
    }

    public async Task RollbackTransactionAsync(string connectionString, string transactionId)
    {
        if (_activeTransactions.TryRemove(transactionId, out var transaction))
        {
            await transaction.EndAsync(db => db.Rollback());
        }
    }

    public async Task<QueryResult> ExecuteInTransactionAsync(string connectionString, string query, string transactionId, CancellationToken cancellationToken)
    {
        if (!_activeTransactions.TryGetValue(transactionId, out var transaction))
        {
            return new QueryResult { Error = TransactionNotOpenMessage };
        }

        if (TransactionStatementGuard.ForLiteDb(query) is { } refusal)
        {
            return new QueryResult { Error = refusal };
        }

        var result = await transaction.RunAsync(db => ExecuteStatement(db, query, cancellationToken));

        if (await transaction.HasEndedAsync())
        {
            await RollbackTransactionAsync(connectionString, transactionId);
            result.TransactionEnded = true;
            if (result.ErrorDetail is { } error)
            {
                var end = EndedTransactionText.RolledBack("LiteDB");
                result.SetError(error with { Raw = $"{result.Error} {end}", Message = $"{error.Message} {end}" });
            }
        }

        return result;
    }

    private static QueryResult ExecuteStatement(LiteDatabase db, string query, CancellationToken cancellationToken)
    {
        var result = new QueryResult();
        try
        {
            using var reader = db.Execute(query);

            if (reader.HasValues)
            {
                var isFirstRow = true;

                foreach (var value in reader.ToEnumerable())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (value.IsDocument)
                    {
                        var doc = value.AsDocument;

                        if (isFirstRow)
                        {
                            foreach (var key in doc.Keys)
                            {
                                result.Columns.Add(key);
                            }
                            isFirstRow = false;
                        }

                        var row = new Dictionary<string, object>();
                        foreach (var col in result.Columns)
                        {
                            row[col] = doc.ContainsKey(col) ? ConvertBsonValue(doc[col])! : null!;
                        }
                        result.Rows.Add(row);
                    }
                    else
                    {
                        if (isFirstRow)
                        {
                            result.Columns.Add("Result");
                            isFirstRow = false;
                        }
                        result.Rows.Add(new Dictionary<string, object>
                        {
                            ["Result"] = ConvertBsonValue(value)!
                        });
                    }
                }
            }

            SetRowsAffected(query, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            return result;
        }
        catch (Exception ex)
        {
            result.SetError(LiteDBErrors.ToQueryError(ex, query));
            return result;
        }
    }
}
